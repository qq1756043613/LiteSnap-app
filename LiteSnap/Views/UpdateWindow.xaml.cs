using System.Diagnostics;
using System.Windows;
using LiteSnap.Models;
using LiteSnap.Services;

namespace LiteSnap.Views;

public partial class UpdateWindow : Window
{
    private readonly UpdateCheckResult _info;
    private readonly AppSettings _settings;
    private readonly UpdateService _updateService;
    private readonly Action _exitApplicationAction;
    private CancellationTokenSource? _cts;

    public UpdateWindow(
        UpdateCheckResult info,
        AppSettings settings,
        UpdateService updateService,
        Action exitApplicationAction)
    {
        InitializeComponent();
        Icon = IconHelper.GetAppIconSource();

        _info = info;
        _settings = settings;
        _updateService = updateService;
        _exitApplicationAction = exitApplicationAction;

        string currentStr = $"v{info.CurrentVersion.Major}.{info.CurrentVersion.Minor}.{info.CurrentVersion.Build}";
        string latestStr = string.IsNullOrWhiteSpace(info.TagName) ? "最新版本" : info.TagName;
        string sizeStr = info.AssetSizeBytes > 0
            ? $"（约 {Math.Round(info.AssetSizeBytes / 1024.0, 1)} KB）"
            : string.Empty;

        HeaderTitleText.Text = info.HasUpdate ? $"发现新版本 {latestStr}" : "版本信息";
        VersionSummaryText.Text = $"当前版本：{currentStr}  →  最新版本：{latestStr} {sizeStr}";
        ReleaseNotesText.Text = info.ReleaseNotes;

        if (string.IsNullOrWhiteSpace(info.AssetDownloadUrl))
        {
            BtnInstall.IsEnabled = false;
            BtnInstall.Content = "无直接安装包";
        }

        Closed += (_, _) => _cts?.Cancel();
    }

    private async void BtnInstall_Click(object sender, RoutedEventArgs e)
    {
        BtnInstall.IsEnabled = false;
        BtnOpenBrowser.IsEnabled = false;
        BtnCancel.Content = "取消下载";
        ProgressPanel.Visibility = Visibility.Visible;
        DownloadProgressBar.Value = 0;
        ProgressText.Text = "正在从 GitHub Releases 下载新版 LiteSnap.exe ...";

        _cts = new CancellationTokenSource();
        var progress = new Progress<double>(ratio =>
        {
            double pct = Math.Round(ratio * 100.0, 1);
            DownloadProgressBar.Value = pct;
            ProgressText.Text = $"正在下载更新：{pct:F0}%";
        });

        try
        {
            string tempExe = await _updateService.DownloadAssetToTempAsync(_info, _settings, progress, _cts.Token);
            ProgressText.Text = "下载完成，正在自动替换并重启 LiteSnap ...";

            UpdateService.LaunchSelfReplaceAndRestart(tempExe);
            Close();
            _exitApplicationAction();
        }
        catch (OperationCanceledException)
        {
            ProgressText.Text = "已取消下载。";
            BtnInstall.IsEnabled = true;
            BtnOpenBrowser.IsEnabled = true;
            BtnCancel.Content = "稍后再说";
        }
        catch (Exception ex)
        {
            ProgressText.Text = $"更新失败：{ex.Message}";
            BtnInstall.IsEnabled = true;
            BtnOpenBrowser.IsEnabled = true;
            BtnCancel.Content = "关闭";
        }
    }

    private void BtnOpenBrowser_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(_info.ReleasePageUrl) { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell open error
        }
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        if (_cts is not null && !_cts.IsCancellationRequested)
        {
            _cts.Cancel();
            return;
        }
        Close();
    }
}
