using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using SBE1V1K.Core;

namespace SBE1V1K.Flasher;

// Standard authenticated maintenance of an already installed OpenWrt device.
// No discovery, default-password attempts, host-key bypass, bootloader modification,
// recovery trigger, raw-device writes, or forced upgrades.
internal sealed class OpenWrtUpgrade(string knownHosts, string identity)
{
    private const string Host = "root@192.168.1.1";
    private readonly string prefix = "/tmp/sbe-flasher-" + Guid.NewGuid().ToString("N");
    private string RemoteBackup => prefix + ".tar.gz";
    private string RemoteImage => prefix + ".bin";
    private bool staged;
    private string? stagedSha;
    public bool UpgradeRequested { get; private set; }
    public bool Staged => staged;

    private Process NewProcess(string command)
    {
        string executable = Path.Combine(Environment.SystemDirectory, "OpenSSH", "ssh.exe");
        if (!File.Exists(executable))
            throw new FileNotFoundException("请在 Windows 可选功能中安装 OpenSSH 客户端。", executable);
        if (!File.Exists(knownHosts) || !File.Exists(identity))
            throw new FileNotFoundException("请选择已独立验证的 known_hosts 文件和已授权的私钥。");
        var si = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Avoid the user's arbitrary SSH config, proxies or forwarding and never
        // automatically accept an unknown or changed device host key.
        foreach (var arg in new[] { "-F", "NUL", "-T", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
            "-o", "GlobalKnownHostsFile=NUL", "-o", "UserKnownHostsFile=" + knownHosts,
            "-o", "IdentitiesOnly=yes", "-o", "PasswordAuthentication=no",
            "-o", "KbdInteractiveAuthentication=no", "-o", "ClearAllForwardings=yes",
            "-o", "ProxyCommand=none", "-o", "ProxyJump=none", "-o", "ConnectTimeout=8",
            "-o", "ServerAliveInterval=10", "-o", "ServerAliveCountMax=3",
            "-i", identity, Host, command })
            si.ArgumentList.Add(arg);
        var p = new Process { StartInfo = si };
        if (!p.Start()) { p.Dispose(); throw new IOException("无法启动 OpenSSH"); }
        return p;
    }

    private static void Stop(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }

    private async Task<string> TextAsync(string cmd, CancellationToken token)
    {
        using var process = NewProcess(cmd);
        using var registration = token.Register(() => Stop(process));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync(token);
        var errors = process.StandardError.ReadToEndAsync(token);
        await process.WaitForExitAsync(token);
        string stdout = await output, stderr = await errors;
        if (process.ExitCode != 0) throw new IOException($"SSH 或命令失败（{process.ExitCode}）：{stderr.Trim()} {stdout.Trim()}");
        return stdout.Trim();
    }

    public async Task<string> CheckDeviceAsync(CancellationToken token)
    {
        string board = await TextAsync("cat /tmp/sysinfo/board_name", token);
        string mounts = await TextAsync("cat /proc/mounts", token);
        if (!UpgradePolicy.HasPersistentOpenWrtRoot(board, mounts))
            throw new InvalidDataException("设备板型不符，或不是已经安装到持久存储的 OpenWrt；已停止。");
        // Store minimal identity only; do not expose configuration files.
        return board;
    }

    private async Task<string> RemoteHashAsync(string fixedPath, CancellationToken token)
    {
        string line = await TextAsync("sha256sum " + fixedPath, token);
        var match = Regex.Match(line, @"^([a-fA-F0-9]{64})\s+");
        if (!match.Success) throw new InvalidDataException("设备未返回有效 SHA256");
        return match.Groups[1].Value.ToLowerInvariant();
    }

    public async Task<string> BackupAsync(string destination, CancellationToken token, IProgress<string> status)
    {
        await CheckDeviceAsync(token);
        if (File.Exists(destination)) throw new IOException("请使用新备份文件名，不覆盖已有备份。");
        string partial = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(destination))!, ".sbe-backup-" + Guid.NewGuid().ToString("N") + ".partial");
        try
        {
            status.Report("正在创建 OpenWrt 配置备份（不包含原厂 eMMC）");
            await TextAsync("umask 077; sysupgrade -b " + RemoteBackup, token);
            string remoteHash = await RemoteHashAsync(RemoteBackup, token);
            using (var p = NewProcess("cat " + RemoteBackup))
            using (var registration = token.Register(() => Stop(p)))
            {
                p.StandardInput.Close();
                var error = p.StandardError.ReadToEndAsync(token);
                await using var output = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[65536];
                long total = 0;
                int n;
                try
                {
                    while ((n = await p.StandardOutput.BaseStream.ReadAsync(buffer.AsMemory(), token)) > 0)
                    {
                        total += n;
                        if (total > 128L * 1024 * 1024) throw new InvalidDataException("配置备份过大");
                        await output.WriteAsync(buffer.AsMemory(0, n), token);
                    }
                    await p.WaitForExitAsync(token);
                    if (total == 0 || p.ExitCode != 0) throw new IOException("配置备份下载失败：" + await error);
                }
                finally { Stop(p); }
            }
            string localHash = await Inspection.HashAsync(partial, token);
            if (!string.Equals(localHash, remoteHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("配置备份 SHA256 不匹配");
            File.Move(partial, destination, false);
            return localHash;
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
            using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            try { await TextAsync("rm -f " + RemoteBackup, cleanup.Token); } catch { }
        }
    }

    public async Task StageAsync(string firmwarePath, string expectedHash, CancellationToken token,
        IProgress<double> progress, IProgress<string> status)
    {
        staged = false;
        stagedSha = null;
        await CheckDeviceAsync(token);
        var check = await Inspection.InspectFirmwareAsync(firmwarePath, token);
        if (!check.StructureOk || !Inspection.ValidHash(expectedHash) ||
            !check.Sha256.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("镜像重新检查失败");
        status.Report("正在通过认证 SSH 上传固件至临时文件；尚未写入闪存");
        try
        {
            using (var p = NewProcess("umask 077; cat > " + RemoteImage))
            using (var registration = token.Register(() => Stop(p)))
            {
                var stdout = p.StandardOutput.ReadToEndAsync(token);
                var stderr = p.StandardError.ReadToEndAsync(token);
                await using var input = new FileStream(firmwarePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[] buffer = new byte[1024 * 1024];
                int count;
                long total = 0;
                try
                {
                    while ((count = await input.ReadAsync(buffer.AsMemory(), token)) > 0)
                    {
                        await p.StandardInput.BaseStream.WriteAsync(buffer.AsMemory(0, count), token);
                        total += count;
                        progress.Report(90d * total / input.Length);
                    }
                    p.StandardInput.Close();
                    await p.WaitForExitAsync(token);
                    if (p.ExitCode != 0)
                        throw new IOException("上传失败：" + await stderr + await stdout);
                }
                finally { Stop(p); }
            }
            status.Report("正在回读 SHA256 与运行 OpenWrt 标准兼容性检查");
            var remoteSha = await RemoteHashAsync(RemoteImage, token);
            if (!remoteSha.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("设备中的固件摘要不匹配");
            await TextAsync("sysupgrade -T " + RemoteImage, token);
            stagedSha = remoteSha;
            staged = true;
            progress.Report(100);
        }
        catch
        {
            await CleanupAsync();
            throw;
        }
    }

    public async Task RequestUpgradeAsync(IProgress<string> status, CancellationToken preflightToken)
    {
        if (!staged || stagedSha == null || UpgradeRequested)
            throw new InvalidOperationException("尚未完成预检或已经请求升级");
        await CheckDeviceAsync(preflightToken);
        if (!string.Equals(await RemoteHashAsync(RemoteImage, preflightToken), stagedSha, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("设备临时镜像发生变化");
        await TextAsync("sysupgrade -T " + RemoteImage, preflightToken);
        preflightToken.ThrowIfCancellationRequested();
        // No force switch. Retain the standard OpenWrt default configuration behavior.
        UpgradeRequested = true;
        staged = false;
        status.Report("已开始向已认证设备提交标准升级请求。SSH 断开并不代表刷写成功，请等待设备重启。");
        // Do not issue a kill-on-cancel once the install request starts.
        await TextAsync("sysupgrade " + RemoteImage, CancellationToken.None);
    }

    public async Task CleanupAsync()
    {
        if (UpgradeRequested) return;
        staged = false;
        stagedSha = null;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        try { await TextAsync("rm -f " + RemoteImage, timeout.Token); } catch { }
    }
}
