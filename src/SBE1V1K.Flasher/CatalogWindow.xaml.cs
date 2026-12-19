using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using SBE1V1K.Core;

namespace SBE1V1K.Flasher;

public partial class CatalogWindow : Window
{
    private CancellationTokenSource? work;
    private bool initialized;
    public string? ImportedPath { get; private set; }
    public string? ImportedHash { get; private set; }
    public FirmwareReport? ImportedReport { get; private set; }

    public CatalogWindow()
    {
        InitializeComponent();
        initialized = true;
        Closing += (_, args) => { if (work != null) { work.Cancel(); args.Cancel = true; } };
        Gate();
    }

    private void Gate()
    {
        if (!initialized) return;
        Download.IsEnabled = work == null && Results.SelectedItem is FirmwareAsset &&
            Inspection.ValidHash(Digest.Text) && Trust.IsChecked == true;
    }

    private void Begin(string message)
    {
        work = new CancellationTokenSource(TimeSpan.FromMinutes(8));
        OfficialButton.IsEnabled = false;
        GitHubButton.IsEnabled = false;
        Results.IsEnabled = false;
        Repository.IsEnabled = false;
        Digest.IsEnabled = false;
        Trust.IsEnabled = false;
        CancelWork.IsEnabled = true;
        Status.Text = message;
        Transfer.Value = 0;
        Gate();
    }
    private void End()
    {
        work?.Dispose(); work = null;
        OfficialButton.IsEnabled = true;
        GitHubButton.IsEnabled = true;
        Results.IsEnabled = true;
        Repository.IsEnabled = true;
        Digest.IsEnabled = true;
        Trust.IsEnabled = true;
        CancelWork.IsEnabled = false;
        Gate();
    }
    private async Task QueryAsync(Func<CancellationToken, Task<IReadOnlyList<FirmwareAsset>>> query)
    {
        if (work != null) return;
        Results.ItemsSource = null;
        Begin("查询中…");
        try
        {
            var data = await query(work!.Token);
            Results.ItemsSource = data;
            if (data.Count > 0) Results.SelectedIndex = 0;
            Status.Text = data.Count == 0 ? "没有匹配的 sysupgrade 资产" : $"找到 {data.Count} 个匹配镜像";
        }
        catch (OperationCanceledException) { Status.Text = "请求取消或超时"; }
        catch (Exception e) { Status.Text = "查询失败：" + e.Message; }
        finally { End(); }
    }
    private async void Official_Click(object sender, RoutedEventArgs e) =>
        await QueryAsync(FirmwareCatalog.OfficialAsync);
    private async void GitHub_Click(object sender, RoutedEventArgs e)
    {
        var repo = Repository.Text;
        await QueryAsync(token => FirmwareCatalog.GitHubAsync(repo, token));
    }
    private void Results_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!initialized) return;
        Digest.Text = (Results.SelectedItem as FirmwareAsset)?.Sha256 ?? "";
        Trust.IsChecked = false;
        Gate();
    }
    private void Trust_Changed(object sender, RoutedEventArgs e) => Gate();
    private void Digest_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!initialized) return;
        Trust.IsChecked = false;
        Gate();
    }
    private void Cancel_Click(object sender, RoutedEventArgs e) => work?.Cancel();
    private async void Download_Click(object sender, RoutedEventArgs e)
    {
        if (work != null || Results.SelectedItem is not FirmwareAsset asset ||
            Trust.IsChecked != true || !Inspection.ValidHash(Digest.Text)) return;
        var save = new SaveFileDialog { FileName = asset.Name, Filter = "Firmware|*.bin;*.tar|所有文件|*.*",
            OverwritePrompt = true, AddExtension = false };
        if (save.ShowDialog() != true) return;
        if (File.Exists(save.FileName)) { Status.Text = "请选择尚不存在的文件名，防止覆盖已有固件"; return; }
        string expected = Digest.Text.Trim();
        Begin("下载中…");
        bool success = false;
        try
        {
            var progress = new Progress<double>(p => Transfer.Value = p);
            ImportedReport = await FirmwareCatalog.DownloadAsync(asset, expected, save.FileName, work!.Token, progress);
            ImportedPath = save.FileName;
            ImportedHash = expected;
            Status.Text = "下载与校验成功";
            success = true;
        }
        catch (OperationCanceledException) { Status.Text = "下载取消或超时"; }
        catch (Exception ex) { Status.Text = "下载失败：" + ex.Message; }
        finally { End(); }
        if (success) DialogResult = true;
    }
}
