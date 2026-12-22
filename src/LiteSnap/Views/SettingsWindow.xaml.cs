using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LiteSnap.Models;
using LiteSnap.Services;
using WpfColor = System.Windows.Media.Color;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace LiteSnap.Views;

public partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;
    private readonly WeChatDetector _weChatDetector;
    private readonly Action _onSettingsApplied;
    private readonly Action _onCheckUpdateRequested;

    private HotkeySpec _draftPrimary;
    private HotkeySpec _draftFallback;

    public SettingsWindow(
        AppSettings settings,
        WeChatDetector weChatDetector,
        Action onSettingsApplied,
        Action onCheckUpdateRequested)
    {
        InitializeComponent();
        Icon = IconHelper.GetAppIconSource();

        _settings = settings;
        _weChatDetector = weChatDetector;
        _onSettingsApplied = onSettingsApplied;
        _onCheckUpdateRequested = onCheckUpdateRequested;

        _draftPrimary = settings.PrimaryHotkey.Clone();
        _draftFallback = settings.FallbackHotkey.Clone();

        PrimaryHotkeyBox.Text = _draftPrimary.FormatDisplay();
        FallbackHotkeyBox.Text = _draftFallback.FormatDisplay();
        YieldToWeChatCheck.IsChecked = settings.YieldToWeChat;
        SaveDirBox.Text = settings.LastSaveDirectory;
        StartWithWindowsCheck.IsChecked = StartupService.IsStartupEnabled();

        VersionBadgeText.Text = $"当前版本 v{UpdateService.GetCurrentVersionString()}";
        UpdateRepoBox.Text = settings.UpdateRepo;
        AutoCheckUpdatesCheck.IsChecked = settings.AutoCheckUpdates;

        RefreshWeChatStatus();
    }

    private void RefreshWeChatStatus()
    {
        bool yield = YieldToWeChatCheck.IsChecked == true;
        WeChatStatusText.Text = _weChatDetector.GetStatusDescription(_draftPrimary, yield);
    }

    private void YieldToWeChatCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) RefreshWeChatStatus();
    }

    private void BtnRefreshWeChat_Click(object sender, RoutedEventArgs e)
    {
        RefreshWeChatStatus();
    }

    private void HotkeyBox_GotFocus(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb)
        {
            tb.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(0x07, 0xC1, 0x60));
            tb.Background = new SolidColorBrush(WpfColor.FromRgb(0xEE, 0xFB, 0xF3));
        }
    }

    private void HotkeyBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.TextBox tb)
        {
            tb.BorderBrush = new SolidColorBrush(WpfColor.FromRgb(0xCF, 0xD5, 0xDC));
            tb.Background = new SolidColorBrush(WpfColor.FromRgb(0xF5, 0xF7, 0xFA));
        }
    }

    private void PrimaryHotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TryCaptureHotkey(e, out var spec))
        {
            _draftPrimary = spec;
            PrimaryHotkeyBox.Text = spec.FormatDisplay();
            RefreshWeChatStatus();
        }
        e.Handled = true;
    }

    private void FallbackHotkeyBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TryCaptureHotkey(e, out var spec))
        {
            _draftFallback = spec;
            FallbackHotkeyBox.Text = spec.FormatDisplay();
        }
        e.Handled = true;
    }

    private static bool TryCaptureHotkey(KeyEventArgs e, out HotkeySpec spec)
    {
        spec = new HotkeySpec();
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt
            or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return false;
        }

        if (key == Key.Back || key == Key.Delete)
        {
            spec = new HotkeySpec(false, false, false, false, 0);
            return true;
        }

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return false;

        var mods = Keyboard.Modifiers;
        bool ctrl = (mods & ModifierKeys.Control) != 0;
        bool alt = (mods & ModifierKeys.Alt) != 0;
        bool shift = (mods & ModifierKeys.Shift) != 0;
        bool win = (mods & ModifierKeys.Windows) != 0;

        // Allow function keys (F1..F12) and PrintScreen without modifiers; other keys require a modifier
        bool isFunctionOrPrtSc = (vk >= 0x70 && vk <= 0x7B) || vk == 0x2C;
        if (!isFunctionOrPrtSc && !ctrl && !alt && !shift && !win)
            return false;

        spec = new HotkeySpec(ctrl, alt, shift, win, vk);
        return true;
    }

    private void BtnBrowseDir_Click(object sender, RoutedEventArgs e)
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog
        {
            Description = "选择默认截图保存文件夹",
            InitialDirectory = Directory.Exists(SaveDirBox.Text) ? SaveDirBox.Text : AppSettings.DefaultSaveDir,
            UseDescriptionForTitle = true
        };
        if (dlg.ShowDialog() == System.Windows.Forms.DialogResult.OK && !string.IsNullOrWhiteSpace(dlg.SelectedPath))
        {
            SaveDirBox.Text = dlg.SelectedPath;
        }
    }

    private void BtnOpenDir_Click(object sender, RoutedEventArgs e)
    {
        var dir = string.IsNullOrWhiteSpace(SaveDirBox.Text) ? AppSettings.DefaultSaveDir : SaveDirBox.Text;
        try
        {
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{dir}\"") { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell error
        }
    }

    private void BtnResetDefaults_Click(object sender, RoutedEventArgs e)
    {
        _draftPrimary = new HotkeySpec(false, true, false, false, 0x41);   // Alt+A
        _draftFallback = new HotkeySpec(true, true, false, false, 0x41);   // Ctrl+Alt+A
        PrimaryHotkeyBox.Text = _draftPrimary.FormatDisplay();
        FallbackHotkeyBox.Text = _draftFallback.FormatDisplay();
        YieldToWeChatCheck.IsChecked = true;
        SaveDirBox.Text = AppSettings.DefaultSaveDir;
        UpdateRepoBox.Text = AppSettings.DefaultUpdateRepo;
        AutoCheckUpdatesCheck.IsChecked = true;
        RefreshWeChatStatus();
    }

    private void BtnCheckUpdateNow_Click(object sender, RoutedEventArgs e)
    {
        _settings.UpdateRepo = UpdateService.NormalizeRepoSlug(UpdateRepoBox.Text);
        _settings.Save();
        _onCheckUpdateRequested();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e) => Close();

    private void BtnSave_Click(object sender, RoutedEventArgs e)
    {
        _settings.PrimaryHotkey = _draftPrimary.Clone();
        _settings.FallbackHotkey = _draftFallback.Clone();
        _settings.YieldToWeChat = YieldToWeChatCheck.IsChecked == true;
        _settings.LastSaveDirectory = string.IsNullOrWhiteSpace(SaveDirBox.Text)
            ? AppSettings.DefaultSaveDir
            : SaveDirBox.Text.Trim();
        _settings.StartWithWindows = StartWithWindowsCheck.IsChecked == true;
        _settings.UpdateRepo = UpdateService.NormalizeRepoSlug(UpdateRepoBox.Text);
        _settings.AutoCheckUpdates = AutoCheckUpdatesCheck.IsChecked == true;

        _settings.EnsureSaveDirectoryExists();
        _settings.Save();
        StartupService.SetStartupEnabled(_settings.StartWithWindows);

        _onSettingsApplied();
        Close();
    }
}
