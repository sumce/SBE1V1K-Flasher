using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Win32;
using SBE1V1K.Core;

namespace SBE1V1K.Flasher;

public partial class MainWindow : Window
{
    private string? firmwareFile, backupFile, backupHash;
    private FirmwareReport? report;
    private CancellationTokenSource? operation;
    private bool initialized;
    public MainWindow()
    {
        InitializeComponent();
        initialized = true;
        RefreshAdapters();
        Log("程序就绪。未执行任何网卡修改或设备写入。");
        UpdateGate();
    }
    private void Log(string message)
    {
        Logs.AppendText($"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}");
        Logs.ScrollToEnd();
    }
    private static string? Choose(string title, string filter)
    {
        var d = new OpenFileDialog { Title = title, Filter = filter, CheckFileExists = true };
        return d.ShowDialog() == true ? d.FileName : null;
    }
    private void RefreshAdapters()
    {
        try
        {
            string? id = (Adapters.SelectedItem as AdapterReport)?.Id;
            var list = Inspection.GetAdapters();
            Adapters.ItemsSource = list;
            Adapters.SelectedItem = list.FirstOrDefault(x => x.Id == id) ?? list.FirstOrDefault();
            if (list.Count == 0) AdapterInfo.Text = "未找到有线网卡。";
            Log($"识别到 {list.Count} 个有线网卡。");
        }
        catch (Exception e) { Log("网卡读取失败：" + e.Message); }
        UpdateGate();
    }
    private void Refresh_Click(object sender, RoutedEventArgs e) => RefreshAdapters();
    private void Adapters_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized) return;
        if (Adapters.SelectedItem is AdapterReport a)
            AdapterInfo.Text = $"{a.Description}  |  {a.State} · {a.Speed}  |  IPv4: {(string.IsNullOrWhiteSpace(a.Addresses) ? "未分配" : a.Addresses)}";
        DeviceConfirmed.IsChecked = false;
        BackupConfirmed.IsChecked = false;
        UpdateGate();
    }
    private void ChooseFirmware_Click(object sender, RoutedEventArgs e)
    {
        if (operation != null) return;
        string? p = Choose("选择 SBE1V1K sysupgrade", "Firmware (*.bin;*.tar)|*.bin;*.tar|所有文件|*.*");
        if (p == null) return;
        firmwareFile = p;
        FirmwarePath.Text = p;
        report = null;
        ExpectedHash.Text = "";
        FirmwareStatus.Text = "等待检查";
        FirmwareStatus.Foreground = Brushes.SlateGray;
        FirmwareDetails.Text = "请选择可信校验值并检查镜像。";
        DeviceConfirmed.IsChecked = false;
        Log("选择固件：" + Path.GetFileName(p));
        UpdateGate();
    }
    private void Catalog_Click(object sender, RoutedEventArgs e)
    {
        if (operation != null) return;
        var dialog = new CatalogWindow { Owner = this };
        if (dialog.ShowDialog() != true || dialog.ImportedPath == null || dialog.ImportedReport == null) return;
        firmwareFile = dialog.ImportedPath;
        FirmwarePath.Text = firmwareFile;
        report = dialog.ImportedReport;
        ExpectedHash.Text = dialog.ImportedHash ?? "";
        DeviceConfirmed.IsChecked = false;
        RenderFirmware();
        Log("从在线目录下载并检查固件：" + Path.GetFileName(firmwareFile));
        UpdateGate();
    }
    private void ManagementMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized) return;
        DeviceConfirmed.IsChecked = false;
        UpdateGate();
    }
    private void Manifest_Click(object sender, RoutedEventArgs e)
    {
        if (firmwareFile == null) { MessageBox.Show("请先选择固件。"); return; }
        string? f = Choose("选择 SHA-256 清单", "校验清单|sha256sums;sha256sum.txt;SHA256SUMS;*.txt;*.sha256|所有文件|*.*");
        if (f == null) return;
        try
        {
            string? expected = Inspection.FindChecksum(f, Path.GetFileName(firmwareFile));
            if (expected == null)
            {
                ExpectedHash.Text = "";
                Log("清单中没有唯一匹配的校验条目。");
                MessageBox.Show("清单中没有唯一匹配的校验条目。");
            }
            else
            {
                ExpectedHash.Text = expected;
                Log("读取校验清单成功。仍需确认清单来源可信。");
            }
        }
        catch (Exception ex) { Log("读取清单失败：" + ex.Message); }
    }
    private void ExpectedHash_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (initialized) { RenderFirmware(); UpdateGate(); }
    }
    private bool FirmwareValid => report?.StructureOk == true &&
        Inspection.ValidHash(ExpectedHash.Text) &&
        report.Sha256.Equals(ExpectedHash.Text.Trim(), StringComparison.OrdinalIgnoreCase);
    private void RenderFirmware()
    {
        if (report == null) return;
        FirmwareStatus.Text = FirmwareValid ? "结构和 SHA-256 匹配" :
            !report.StructureOk ? "镜像结构不符合要求" :
            !Inspection.ValidHash(ExpectedHash.Text) ? "待输入可信 SHA-256" : "SHA-256 不匹配";
        FirmwareStatus.Foreground = FirmwareValid ? Brushes.SeaGreen : Brushes.DarkGoldenrod;
        FirmwareDetails.Text = $"{report.Message}  |  {report.Bytes / 1048576d:F2} MiB\n板型：{report.Board}  ·  Kernel: {report.KernelBytes / 1048576d:F2} MiB  ·  Root: {report.RootBytes / 1048576d:F2} MiB\nSHA-256: {report.Sha256}";
    }
    private void Begin(string text)
    {
        operation = new CancellationTokenSource();
        CancelButton.IsEnabled = true;
        VerifyButton.IsEnabled = false;
        Progress.Value = 0;
        Activity.Text = text;
        UpdateGate();
    }
    private void End(string text)
    {
        operation?.Dispose();
        operation = null;
        CancelButton.IsEnabled = false;
        VerifyButton.IsEnabled = true;
        Activity.Text = text;
        UpdateGate();
    }
    private System.Progress<double> ProgressReporter() => new(p => Progress.Value = Math.Clamp(p, 0, 100));

    private async void VerifyFirmware_Click(object sender, RoutedEventArgs e)
    {
        if (firmwareFile == null) { MessageBox.Show("请先选择固件。"); return; }
        if (operation != null) return;
        report = null;
        Begin("正在检查镜像结构和 SHA-256…");
        string end = "检查完成";
        try
        {
            var token = operation!.Token;
            var progress = ProgressReporter();
            var p = firmwareFile;
            report = await Task.Run(() => Inspection.InspectFirmwareAsync(p, token, progress), token);
            RenderFirmware();
            Log(FirmwareStatus.Text + "：" + report.FileName);
        }
        catch (OperationCanceledException) { end = "已取消"; FirmwareStatus.Text = "已取消检查"; }
        catch (Exception ex) { end = "检查失败"; FirmwareStatus.Text = "检查失败"; Log(ex.Message); }
        finally { End(end); }
    }

    private async void ChooseBackup_Click(object sender, RoutedEventArgs e)
    {
        if (operation != null) return;
        var p = Choose("选择已经保存的原厂备份", "备份文件|*.tar;*.img;*.gz;*.bin;*.zip|所有文件|*.*");
        if (p == null) return;
        backupFile = p;
        BackupPath.Text = p;
        BackupConfirmed.IsChecked = false;
        BackupConfirmed.IsEnabled = false;
        backupHash = null;
        Begin("正在读取备份 SHA-256…");
        string end = "备份读取完成";
        try
        {
            if (new FileInfo(p).Length == 0) throw new InvalidDataException("备份为空文件。");
            backupHash = await Inspection.HashAsync(p, operation!.Token, ProgressReporter());
            BackupStatus.Text = $"大小：{new FileInfo(p).Length / 1048576d:N2} MiB\nSHA-256: {backupHash}\n仅已计算文件指纹；设备归属和内容完整性仍需人工核对。";
            BackupConfirmed.IsEnabled = true;
            Log("备份文件指纹已计算：" + Path.GetFileName(p));
        }
        catch (OperationCanceledException) { end = "已取消"; BackupStatus.Text = "备份检查取消"; }
        catch (Exception ex) { end = "备份检查失败"; BackupStatus.Text = end; Log(ex.Message); }
        finally { End(end); }
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => operation?.Cancel();
    private void Gate_Changed(object sender, RoutedEventArgs e) { if (initialized) UpdateGate(); }
    private void UpdateGate()
    {
        if (!initialized) return;
        string? reason = operation != null ? "检查进行中" :
            Adapters.SelectedItem is not AdapterReport { State: "Up" } ? "请选择已连接的有线网卡" :
            !FirmwareValid ? "等待匹配的镜像结构与 SHA-256" :
            backupHash == null || BackupConfirmed.IsChecked != true ? "等待人工确认原厂备份" :
            DeviceConfirmed.IsChecked != true ? "等待确认设备及分区布局" : null;
        OpenButton.IsEnabled = reason == null;
        StandardUpgradeButton.IsEnabled = operation == null && FirmwareValid &&
            Adapters.SelectedItem is AdapterReport current && UpgradePolicy.IsDirectAdapter(current.State, current.Addresses);
        GateStatus.Text = reason ?? "准备完成，可进入设备管理页";
        GateStatus.Foreground = reason == null ? Brushes.SeaGreen : Brushes.SlateGray;
    }
    private void StandardUpgrade_Click(object sender, RoutedEventArgs e)
    {
        UpdateGate();
        if (!StandardUpgradeButton.IsEnabled || firmwareFile == null || report == null) return;
        var win = new UpgradeWindow(firmwareFile, report.Sha256) { Owner = this };
        win.ShowDialog();
    }
    private async void OpenManagement_Click(object sender, RoutedEventArgs e)
    {
        UpdateGate();
        if (!OpenButton.IsEnabled || firmwareFile == null || backupFile == null) return;
        // Rehash both before handing off; don't claim that this authenticates or writes the device.
        string managementUrl = ManagementMode.SelectedIndex == 0 ? "http://192.168.255.1/" : "http://192.168.1.1/";
        Begin("重新确认文件未发生改变…");
        string end = "就绪";
        try
        {
            var token = operation!.Token;
            string firmwareSha = await Inspection.HashAsync(firmwareFile, token, ProgressReporter());
            string currentBackup = await Inspection.HashAsync(backupFile, token, ProgressReporter());
            if (!firmwareSha.Equals(report!.Sha256, StringComparison.OrdinalIgnoreCase) ||
                !currentBackup.Equals(backupHash, StringComparison.OrdinalIgnoreCase))
            {
                report = null; backupHash = null;
                BackupConfirmed.IsChecked = false; BackupConfirmed.IsEnabled = false;
                FirmwareStatus.Text = "文件已改变，请重新检查";
                BackupStatus.Text = "请重新选择备份并核对。";
                end = "文件变化，已阻止";
                Log("原文件已发生改变，取消交接。");
                return;
            }
            if (!FirmwareValid || BackupConfirmed.IsChecked != true || DeviceConfirmed.IsChecked != true ||
                Adapters.SelectedItem is not AdapterReport { State: "Up" })
            {
                end = "确认状态已改变";
                Log("确认状态已改变，取消交接。");
                return;
            }
            // Manual handoff to an existing management interface only.
            if (MessageBox.Show("仅打开设备的现有管理页，不会上传或刷写文件。请确认电脑直连的是你的 SBE1V1K，且设备已经提供此管理页。", "确认打开管理页", MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
                return;
            Process.Start(new ProcessStartInfo(managementUrl) { UseShellExecute = true });
            Log("已请求打开现有管理页 " + managementUrl + "；没有自动写入。");
        }
        catch (OperationCanceledException) { end = "已取消"; }
        catch (Exception ex) { end = "交接失败"; Log(ex.Message); }
        finally { End(end); }
    }
    private void SaveLog_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog { FileName = "SBE1V1K-log.txt", Filter = "Log|*.txt" };
        if (dialog.ShowDialog() != true) return;
        try { File.WriteAllText(dialog.FileName, Logs.Text); Log("日志已保存。"); }
        catch (Exception ex) { MessageBox.Show("保存失败：" + ex.Message); }
    }
}
