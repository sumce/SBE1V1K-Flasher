using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Net.NetworkInformation;

namespace SBE1V1K.Core;

public record FirmwareReport(string FileName, long Bytes, string Sha256,
    string Board, long KernelBytes, long RootBytes, bool StructureOk, string Message);
public record AdapterReport(string Name, string Description, string Id, string Addresses,
    string State, string Speed);

public static class Inspection
{
    private const string Prefix = "sysupgrade-askey_sbe1v1k/";

    public static async Task<string> HashAsync(string path, CancellationToken token = default,
        IProgress<double>? progress = null)
    {
        await using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await HashStreamAsync(fs, token, progress);
    }

    private static async Task<string> HashStreamAsync(FileStream fs, CancellationToken token, IProgress<double>? progress)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[1024 * 1024];
        var total = fs.Length;
        int count;
        while ((count = await fs.ReadAsync(buffer.AsMemory(), token)) != 0)
        {
            hash.AppendData(buffer, 0, count);
            progress?.Report(total > 0 ? (double)fs.Position / total * 100 : 100);
        }
        progress?.Report(100);
        return Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
    }

    public static string? FindChecksum(string manifest, string fileName)
    {
        // Exact basename, no substring matching.
        var matches = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var raw in File.ReadLines(manifest))
        {
            var m = Regex.Match(raw.Trim(), @"^([A-Fa-f0-9]{64})\s+\*?(.+)$");
            if (!m.Success) continue;
            var basename = m.Groups[2].Value.Trim().Replace('\\', '/').Split('/').Last();
            if (string.Equals(basename, fileName, StringComparison.Ordinal))
                matches.Add(m.Groups[1].Value.ToLowerInvariant());
        }
        return matches.Count == 1 ? matches.Single() : null;
    }

    public static bool ValidHash(string input) =>
        Regex.IsMatch(input.Trim(), @"^[A-Fa-f0-9]{64}$");

    public static async Task<FirmwareReport> InspectFirmwareAsync(string path,
        CancellationToken token = default, IProgress<double>? progress = null)
    {
        // Use the same open handle for hashing and inspection.
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            1024 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        var size = stream.Length;
        var sha = await HashStreamAsync(stream, token, progress);
        stream.Position = 0;
        string board = "";
        long kernel = 0, root = 0;
        bool sawControl = false, sawKernel = false, sawRoot = false;
        try
        {
            using var tar = new TarReader(stream, leaveOpen: true);
            TarEntry? entry;
            while ((entry = tar.GetNextEntry(copyData: false)) != null)
            {
                token.ThrowIfCancellationRequested();
                string name = entry.Name;
                if (name.StartsWith("./", StringComparison.Ordinal)) name = name[2..];
                if (name == Prefix.TrimEnd('/') || name == Prefix)
                {
                    if (entry.EntryType != TarEntryType.Directory) throw new InvalidDataException("板型目录格式错误");
                    continue;
                }
                if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    throw new InvalidDataException("固件包含不支持的条目类型");
                switch (name)
                {
                    case Prefix + "CONTROL":
                        if (sawControl || sawKernel || sawRoot || entry.Length <= 0 || entry.Length > 4096)
                            throw new InvalidDataException("CONTROL 顺序或长度异常");
                        sawControl = true;
                        using (var r = new StreamReader(entry.DataStream!, Encoding.UTF8, true, 1024, true))
                        {
                            var control = r.ReadToEnd();
                            var boards = control.Split('\n').Select(s => s.Trim())
                                .Where(s => s.StartsWith("BOARD=", StringComparison.Ordinal)).ToArray();
                            if (boards.Length == 1) board = boards[0][6..].Trim();
                        }
                        break;
                    case Prefix + "kernel":
                        if (!sawControl || sawKernel || sawRoot || entry.Length <= 0 || entry.Length > size)
                            throw new InvalidDataException("kernel 长度或顺序异常");
                        sawKernel = true;
                        kernel = entry.Length;
                        break;
                    case Prefix + "root":
                        if (!sawKernel || sawRoot || entry.Length <= 0 || entry.Length > size)
                            throw new InvalidDataException("root 长度或顺序异常");
                        sawRoot = true;
                        root = entry.Length;
                        break;
                    default:
                        throw new InvalidDataException("不支持的固件文件结构");
                }
                // Consume and verify every declared byte without extracting to disk.
                if (entry.DataStream is { } data && name != Prefix + "CONTROL")
                {
                    if (data.CanSeek) data.Seek(0, SeekOrigin.Begin);
                    var buffer = new byte[64 * 1024];
                    long read = 0;
                    int n;
                    while ((n = await data.ReadAsync(buffer.AsMemory(), token)) > 0) read += n;
                    if (read != entry.Length) throw new EndOfStreamException("镜像成员已截断");
                }
            }
            bool ok = sawControl && sawKernel && sawRoot && board == "askey_sbe1v1k";
            return new(Path.GetFileName(path), size, sha, board, kernel, root, ok,
                ok ? "识别到 SBE1V1K sysupgrade 容器" : "缺少匹配的 CONTROL/kernel/root");
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException)
        {
            return new(Path.GetFileName(path), size, sha, board, kernel, root, false, "结构检查失败：" + e.Message);
        }
    }

    public static IReadOnlyList<AdapterReport> GetAdapters() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.GigabitEthernet
                or NetworkInterfaceType.FastEthernetFx or NetworkInterfaceType.FastEthernetT)
            .Select(n =>
            {
                var ip = n.GetIPProperties().UnicastAddresses
                    .Where(u => u.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    .Select(u => u.Address.ToString());
                return new AdapterReport(n.Name, n.Description, n.Id, string.Join(" / ", ip),
                    n.OperationalStatus.ToString(), n.Speed > 0 ? $"{n.Speed / 1_000_000:N0} Mbps" : "未知");
            })
            .OrderByDescending(n => n.State == "Up").ThenBy(n => n.Name).ToArray();
}
