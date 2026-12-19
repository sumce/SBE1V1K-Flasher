using System.IO;
using System.Windows;
using Microsoft.Win32;
using SBE1V1K.Core;

namespace SBE1V1K.Flasher;

public partial class UpgradeWindow : Window
{
    private readonly string firmware, hash;
    private bool initialized, checkedDevice, backedUp, busy, requested;
    private CancellationTokenSource? work;
    private OpenWrtUpgrade? client;

    public UpgradeWindow(string firmwarePath, string expectedHash)
    {
        firmware = firmwarePath;
        hash = expectedHash;
        InitializeComponent();
        initialized = true;
        ImageInfo.Text = Path.GetFileName(firmware) + "\nSHA256: " + hash;
        Closing += async (_, e) =>
        {
            if (busy)
            {
                e.Cancel = true;
                if (!requested) work?.Cancel();
                return;
            }
            if (client is { Staged: true } && !requested)
            {
                e.Cancel = true;
                busy = true;
                await client.CleanupAsync();
                busy = false;
                Close();
            }
        };
        Gate();
    }
    private void Gate()
    {
        if (!initialized) return;
        ChooseHosts.IsEnabled = ChooseKey.IsEnabled = Direct.IsEnabled = !busy && !requested && !checkedDevice;
        Connect.IsEnabled = !busy && !requested && !checkedDevice && Direct.IsChecked == true &&
            File.Exists(HostsPath.Text) && File.Exists(KeyPath.Text);
        Backup.IsEnabled = !busy && !requested && checkedDevice && client?.Staged != true;
        Stage.IsEnabled = !busy && !requested && checkedDevice && backedUp && client?.Staged != true;
        Confirmed.IsEnabled = !busy && !requested && client?.Staged == true;
        Install.IsEnabled = !busy && !requested && checkedDevice && backedUp && client?.Staged == true &&
            Confirmed.IsChecked == true && Direct.IsChecked == true;
        CancelWork.IsEnabled = busy && !requested;
    }
    private static string? FileChoice(string title)
    {
        var d = new OpenFileDialog { Title = title, CheckFileExists = true, Filter = "文件|*.*" };
        return d.ShowDialog() == true ? d.FileName : null;
    }
    private void Hosts_Click(object sender, RoutedEventArgs e)
    {
        var file = FileChoice("选择可信 known_hosts 文件");
        if (file != null) HostsPath.Text = file;
        Direct.IsChecked = false;
        Gate();
    }
    private void Key_Click(object sender, RoutedEventArgs e)
    {
        var file = FileChoice("选择已授权 SSH 私钥");
        if (file != null) KeyPath.Text = file;
        Direct.IsChecked = false;
        Gate();
    }
    private void Check_Changed(object sender, RoutedEventArgs e) => Gate();
    private void Cancel_Click(object sender, RoutedEventArgs e) => work?.Cancel();
    private async Task RunAsync(Func<CancellationToken, Task> fn, bool canCancel = true)
    {
        if (busy) return;
        busy = true;
        work = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        Gate();
        if (!canCancel) CancelWork.IsEnabled = false;
        try { await fn(work.Token); }
        catch (OperationCanceledException) { ActionStatus.Text = "操作已取消或超时"; }
        catch (Exception ex) { ActionStatus.Text = "操作未完成：" + ex.Message; }
        finally { work.Dispose(); work = null; busy = false; Gate(); }
    }
    private async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (!Connect.IsEnabled) return;
        var candidate = new OpenWrtUpgrade(HostsPath.Text, KeyPath.Text);
        await RunAsync(async token =>
        {
            DeviceStatus.Text = "核验中…";
            string board = await candidate.CheckDeviceAsync(token);
            client = candidate;
            checkedDevice = true;
            DeviceStatus.Text = "已认证并核验持久存储 OpenWrt：" + board;
            ActionStatus.Text = "请保存配置备份";
        });
        if (!checkedDevice) DeviceStatus.Text = "未通过设备核验";
    }
    private async void Backup_Click(object sender, RoutedEventArgs e)
    {
        if (!Backup.IsEnabled || client == null) return;
        var save = new SaveFileDialog { FileName = "SBE1V1K-OpenWrt-config-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".tar.gz", Filter = "配置备份|*.tar.gz" };
        if (save.ShowDialog() != true) return;
        backedUp = false;
        await RunAsync(async token =>
        {
            string sha = await client.BackupAsync(save.FileName, token,
                new System.Progress<string>(s => ActionStatus.Text = s));
            backedUp = true;
            ActionStatus.Text = "配置备份已保存并校验：" + sha;
        });
    }
    private async void Stage_Click(object sender, RoutedEventArgs e)
    {
        if (!Stage.IsEnabled || client == null) return;
        Confirmed.IsChecked = false;
        Progress.Value = 0;
        await RunAsync(async token =>
        {
            await client.StageAsync(firmware, hash, token,
                new System.Progress<double>(n => Progress.Value = n),
                new System.Progress<string>(s => ActionStatus.Text = s));
            ActionStatus.Text = "上传与标准兼容性预检通过；尚未刷写";
        });
    }
    private async void Install_Click(object sender, RoutedEventArgs e)
    {
        if (!Install.IsEnabled || client == null) return;
        if (MessageBox.Show("确认仅升级已经认证的 SBE1V1K OpenWrt。此操作将重启设备。请勿断电。", "最终确认", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        requested = true;
        await RunAsync(async token =>
        {
            try
            {
                await client.RequestUpgradeAsync(new System.Progress<string>(s => ActionStatus.Text = s), token);
                ActionStatus.Text = "升级请求结束。请等待设备重启，再手动验证实际版本；本程序未证明刷写成功。";
            }
            catch (Exception ex) when (client.UpgradeRequested)
            {
                ActionStatus.Text = "升级请求后连接结束，结果未知。请勿立即断电，待设备重启后验证。 " + ex.Message;
            }
            finally { requested = client.UpgradeRequested; }
        }, canCancel: false);
    }
}
