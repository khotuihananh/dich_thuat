using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LumiTrans.Models;
using LumiTrans.Services;
using LumiTrans.Views;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace LumiTrans;

public partial class MainWindow : FluentWindow
{
    public sealed class TessCatalogItemView
    {
        public string Code { get; set; } = string.Empty;
        public string DisplayName { get; set; } = string.Empty;
        public bool IsInstalled { get; set; }
        public bool IsSelected { get; set; }
        public Visibility DownloadButtonVisibility => IsInstalled ? Visibility.Collapsed : Visibility.Visible;
    }

    private enum HotkeyRecordTarget
    {
        None,
        Quick,
        Lens
    }

    private readonly SettingsService _settingsService;
    private readonly LanguagePackService _languagePackService;
    private readonly TranslationService _translationService;
    private readonly InputHookService _inputHookService;
    private readonly Action _startLensCallback;

    private bool _isLoadingSettings = true;
    private bool _allowRealClose;
    private HotkeyRecordTarget _recordingTarget = HotkeyRecordTarget.None;
    private CancellationTokenSource? _liveTranslateCts;

    public MainWindow(
        SettingsService settingsService,
        LanguagePackService languagePackService,
        TranslationService translationService,
        InputHookService inputHookService,
        Action startLensCallback)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _languagePackService = languagePackService;
        _translationService = translationService;
        _inputHookService = inputHookService;
        _startLensCallback = startLensCallback;

        HubSourceLangCombo.ItemsSource = TranslationService.SupportedSourceLanguages;
        HubTargetLangCombo.ItemsSource = TranslationService.SupportedTargetLanguages;

        LoadSettingsToUi();
    }

    public void PrepareForExit() => _allowRealClose = true;

    public void OpenWithText(string sourceText, string translatedText)
    {
        NavTranslateBtn.IsChecked = true;
        HubSourceBox.Text = sourceText;
        HubTargetBox.Text = translatedText;
        ShowAndFocus();
    }

    public void ShowAndFocus()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Activate();
    }

    private void LoadSettingsToUi()
    {
        _isLoadingSettings = true;
        var s = _settingsService.Current;

        HubSourceLangCombo.SelectedValue = s.SourceLanguage;
        HubTargetLangCombo.SelectedValue = s.TargetLanguage;

        SelectComboItemByTag(QuickModeCombo, s.QuickTriggerMode.ToString());
        SelectComboItemByTag(OcrEngineCombo, s.OcrEngine.ToString());
        SelectComboItemByTag(ProviderCombo, s.TranslationProvider.ToString());

        StartWithWindowsCheck.IsChecked = s.StartWithWindows;
        AutoReverseCheck.IsChecked = s.AutoReverseViEn;
        RestoreClipCheck.IsChecked = s.RestoreClipboardAfterCapture;
        AutoCopyCheck.IsChecked = s.AutoCopyTranslation;
        DarkThemeCheck.IsChecked = s.DarkTheme;
        ApiKeyBox.Password = s.ApiKey;
        AiModelBox.Text = s.AiModel;

        UpdateHotkeyDisplay();
        RefreshOcrCatalog();
        RefreshWinOcrStatus();
        _isLoadingSettings = false;
    }

    private void UpdateHotkeyDisplay()
    {
        var s = _settingsService.Current;
        HotkeyHintText.Text = $"Dịch nhanh: {s.QuickHotkeyDisplay}  •  Lens: {s.LensHotkeyDisplay}";
        QuickHotkeyBtn.Content = _recordingTarget == HotkeyRecordTarget.Quick
            ? "⌨ Nhấn phím hoặc tổ hợp phím mới... (Esc để hủy)"
            : $"{s.QuickHotkeyDisplay}  (nhấp để đổi)";
        LensHotkeyBtn.Content = _recordingTarget == HotkeyRecordTarget.Lens
            ? "⌨ Nhấn phím hoặc tổ hợp phím mới... (Esc để hủy)"
            : $"{s.LensHotkeyDisplay}  (nhấp để đổi)";
    }

    private void RefreshOcrCatalog()
    {
        var list = _languagePackService.GetCatalogStatus()
            .Select(x => new TessCatalogItemView
            {
                Code = x.Code,
                DisplayName = x.IsInstalled ? x.DisplayName : $"{x.DisplayName} (Chưa tải)",
                IsInstalled = x.IsInstalled,
                IsSelected = x.IsSelected
            }).ToList();
        TessLangCatalogList.ItemsSource = list;
    }

    private void RefreshWinOcrStatus()
    {
        var installed = LanguagePackService.GetInstalledWindowsOcrLanguages();
        string langs = installed.Count > 0
            ? string.Join(", ", installed.Select(x => $"{x.DisplayName} [{x.Tag}]"))
            : "Không phát hiện gói Windows OCR";
        WinOcrStatusText.Text = $"Windows OCR hiện có trên máy: {langs}";
    }

    private static void SelectComboItemByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        foreach (ComboBoxItem item in combo.Items)
        {
            if (string.Equals(item.Tag?.ToString(), tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedItem = item;
                return;
            }
        }
        if (combo.Items.Count > 0) combo.SelectedIndex = 0;
    }

    private void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        TranslateView.Visibility = NavTranslateBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        SettingsView.Visibility = NavSettingsBtn.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
    }

    private void LensQuickBtn_Click(object sender, RoutedEventArgs e)
    {
        Task.Run(async () =>
        {
            await Task.Delay(120);
            Dispatcher.Invoke(_startLensCallback);
        });
    }

    private async void HubTranslateBtn_Click(object sender, RoutedEventArgs e) => await TranslateHubTextAsync();

    private async void TranslateClipboardBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (System.Windows.Clipboard.ContainsText())
            {
                HubSourceBox.Text = System.Windows.Clipboard.GetText();
                await TranslateHubTextAsync();
            }
        }
        catch { }
    }

    private async Task TranslateHubTextAsync(CancellationToken ct = default)
    {
        string text = HubSourceBox.Text;
        if (string.IsNullOrWhiteSpace(text)) return;

        string sl = HubSourceLangCombo.SelectedValue as string ?? "auto";
        string tl = HubTargetLangCombo.SelectedValue as string ?? _settingsService.Current.TargetLanguage;

        if (string.IsNullOrWhiteSpace(HubTargetBox.Text))
            HubTargetBox.Text = "Đang dịch...";
        HubDictList.Visibility = Visibility.Collapsed;

        try
        {
            var res = await _translationService.TranslateAsync(text, sl, tl, ct, allowAutoReverse: sl == "auto");
            if (ct.IsCancellationRequested) return;

            if (res.Success)
            {
                HubTargetBox.Text = res.TranslatedText;
                HubDetectedBadge.Text = $"{res.DetectedSourceLanguage.ToUpperInvariant()} → {res.TargetLanguage.ToUpperInvariant()} ({res.ProviderName})";

                if (res.DictionaryEntries.Count > 0)
                {
                    HubDictList.ItemsSource = res.DictionaryEntries.Select(d => new QuickPopupWindow.DictionaryEntryView
                    {
                        PartOfSpeech = string.IsNullOrWhiteSpace(d.PartOfSpeech) ? "Nghĩa" : d.PartOfSpeech,
                        TermsDisplay = string.Join(", ", d.Terms)
                    }).ToList();
                    HubDictList.Visibility = Visibility.Visible;
                }
            }
            else
            {
                HubTargetBox.Text = res.ErrorMessage ?? "Lỗi dịch.";
            }
        }
        catch (OperationCanceledException) { }
    }

    private async void HubSourceBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (!IsLoaded) return;

        _liveTranslateCts?.Cancel();
        _liveTranslateCts = new CancellationTokenSource();
        var ct = _liveTranslateCts.Token;

        string text = HubSourceBox.Text;
        if (string.IsNullOrWhiteSpace(text))
        {
            HubTargetBox.Text = string.Empty;
            HubDictList.Visibility = Visibility.Collapsed;
            HubDetectedBadge.Text = string.Empty;
            return;
        }

        try
        {
            await Task.Delay(420, ct);
            if (!ct.IsCancellationRequested)
                await TranslateHubTextAsync(ct);
        }
        catch (OperationCanceledException) { }
    }

    private async void HubTargetLangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isLoadingSettings) return;
        if (HubTargetLangCombo.SelectedValue is string code)
        {
            _settingsService.Current.TargetLanguage = code;
            _settingsService.SaveSettings();
            if (!string.IsNullOrWhiteSpace(HubSourceBox.Text))
                await TranslateHubTextAsync();
        }
    }

    private async void SwapLangBtn_Click(object sender, RoutedEventArgs e)
    {
        string sl = HubSourceLangCombo.SelectedValue as string ?? "auto";
        string tl = HubTargetLangCombo.SelectedValue as string ?? "vi";
        if (sl == "auto") sl = "en";

        HubSourceLangCombo.SelectedValue = tl;
        HubTargetLangCombo.SelectedValue = sl;

        if (!string.IsNullOrWhiteSpace(HubTargetBox.Text))
        {
            HubSourceBox.Text = HubTargetBox.Text;
            await TranslateHubTextAsync();
        }
    }

    private void HubClearBtn_Click(object sender, RoutedEventArgs e)
    {
        HubSourceBox.Text = string.Empty;
        HubTargetBox.Text = string.Empty;
        HubDictList.Visibility = Visibility.Collapsed;
        HubDetectedBadge.Text = string.Empty;
    }

    private async void HubSourceBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.Control)
        {
            await TranslateHubTextAsync();
            e.Handled = true;
        }
    }

    private async void HubCopyTarget_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(HubTargetBox.Text)) return;
        try
        {
            System.Windows.Clipboard.SetText(HubTargetBox.Text);
            HubCopyBtn.Content = "✓ Đã copy";
            await Task.Delay(1500);
            HubCopyBtn.Content = "📋 Copy";
        }
        catch { }
    }

    private async void HubSpeakSource_Click(object sender, RoutedEventArgs e)
    {
        string sl = HubSourceLangCombo.SelectedValue as string ?? "auto";
        await _translationService.SpeakAsync(HubSourceBox.Text, sl);
    }

    private async void HubSpeakTarget_Click(object sender, RoutedEventArgs e)
    {
        string tl = HubTargetLangCombo.SelectedValue as string ?? "vi";
        await _translationService.SpeakAsync(HubTargetBox.Text, tl);
    }

    // --- Custom Hotkey Recorder ---
    private void RecordQuickHotkey_Click(object sender, RoutedEventArgs e) => StartRecordingHotkey(HotkeyRecordTarget.Quick);

    private void RecordLensHotkey_Click(object sender, RoutedEventArgs e) => StartRecordingHotkey(HotkeyRecordTarget.Lens);

    private void StartRecordingHotkey(HotkeyRecordTarget target)
    {
        _recordingTarget = target;
        _inputHookService.IsPaused = true;
        UpdateHotkeyDisplay();
    }

    private void StopRecordingHotkey()
    {
        _recordingTarget = HotkeyRecordTarget.None;
        _inputHookService.IsPaused = false;
        UpdateHotkeyDisplay();
    }

    private void FluentWindow_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (_recordingTarget == HotkeyRecordTarget.None) return;

        e.Handled = true;
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        if (key == Key.Escape)
        {
            StopRecordingHotkey();
            return;
        }

        // Ignore standalone modifier key presses until the main key is pressed
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or
            Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
        {
            return;
        }

        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk <= 0) return;

        int mods = NativeMethods.GetCurrentModifiers();
        var s = _settingsService.Current;

        if (_recordingTarget == HotkeyRecordTarget.Quick)
        {
            s.QuickHotkeyVk = vk;
            s.QuickHotkeyModifiers = mods;
            if (mods != 0)
            {
                s.QuickTriggerMode = QuickTriggerMode.ModifierHotkey;
            }
            else if (s.QuickTriggerMode == QuickTriggerMode.ModifierHotkey)
            {
                s.QuickTriggerMode = QuickTriggerMode.SmartBacktick;
            }

            _isLoadingSettings = true;
            SelectComboItemByTag(QuickModeCombo, s.QuickTriggerMode.ToString());
            _isLoadingSettings = false;
        }
        else if (_recordingTarget == HotkeyRecordTarget.Lens)
        {
            s.LensHotkeyVk = vk;
            s.LensHotkeyModifiers = mods;
        }

        _settingsService.SaveSettings();
        StopRecordingHotkey();
    }

    private void ResetQuickHotkey_Click(object sender, RoutedEventArgs e)
    {
        _recordingTarget = HotkeyRecordTarget.None;
        _inputHookService.IsPaused = false;
        _settingsService.Current.QuickHotkeyVk = 0xC0; // `
        _settingsService.Current.QuickHotkeyModifiers = 0;
        _settingsService.Current.QuickTriggerMode = QuickTriggerMode.SmartBacktick;
        _isLoadingSettings = true;
        SelectComboItemByTag(QuickModeCombo, QuickTriggerMode.SmartBacktick.ToString());
        _isLoadingSettings = false;
        _settingsService.SaveSettings();
        UpdateHotkeyDisplay();
    }

    private void ResetLensHotkey_Click(object sender, RoutedEventArgs e)
    {
        _recordingTarget = HotkeyRecordTarget.None;
        _inputHookService.IsPaused = false;
        _settingsService.Current.LensHotkeyVk = 0x51; // Q
        _settingsService.Current.LensHotkeyModifiers = 1; // Alt
        _settingsService.SaveSettings();
        UpdateHotkeyDisplay();
    }

    private void StartupCheck_Click(object sender, RoutedEventArgs e)
    {
        bool enable = StartWithWindowsCheck.IsChecked == true;
        _settingsService.Current.StartWithWindows = enable;
        SettingsService.SetStartupWithWindows(enable);
        _settingsService.SaveSettings();
    }

    private void SettingControl_Changed(object sender, RoutedEventArgs e) => SaveSettingsFromUi();

    private void ApiConfig_LostFocus(object sender, RoutedEventArgs e) => SaveSettingsFromUi();

    private void SaveSettingsFromUi()
    {
        if (_isLoadingSettings) return;
        var s = _settingsService.Current;

        if (QuickModeCombo.SelectedItem is ComboBoxItem qm && Enum.TryParse<QuickTriggerMode>(qm.Tag?.ToString(), out var mode))
            s.QuickTriggerMode = mode;

        if (OcrEngineCombo.SelectedItem is ComboBoxItem oe && Enum.TryParse<OcrEngineType>(oe.Tag?.ToString(), out var ocrType))
            s.OcrEngine = ocrType;

        if (ProviderCombo.SelectedItem is ComboBoxItem pr && Enum.TryParse<TranslationProviderType>(pr.Tag?.ToString(), out var prov))
            s.TranslationProvider = prov;

        s.AutoReverseViEn = AutoReverseCheck.IsChecked == true;
        s.RestoreClipboardAfterCapture = RestoreClipCheck.IsChecked == true;
        s.AutoCopyTranslation = AutoCopyCheck.IsChecked == true;
        s.ApiKey = ApiKeyBox.Password;
        if (!string.IsNullOrWhiteSpace(AiModelBox.Text))
            s.AiModel = AiModelBox.Text.Trim();

        _settingsService.SaveSettings();
        UpdateHotkeyDisplay();
    }

    private void ThemeCheck_Click(object sender, RoutedEventArgs e)
    {
        bool isDark = DarkThemeCheck.IsChecked == true;
        _settingsService.Current.DarkTheme = isDark;
        _settingsService.SaveSettings();
        ApplicationThemeManager.Apply(isDark ? ApplicationTheme.Dark : ApplicationTheme.Light);
    }

    private void TessLangCheck_Click(object sender, RoutedEventArgs e)
    {
        if (TessLangCatalogList.ItemsSource is not IEnumerable<TessCatalogItemView> items) return;
        var selectedCodes = items.Where(x => x.IsInstalled && x.IsSelected).Select(x => x.Code).ToList();
        if (selectedCodes.Count == 0) selectedCodes.Add("eng");

        _settingsService.Current.TesseractLanguages = string.Join('+', selectedCodes);
        _settingsService.SaveSettings();
    }

    private async void DownloadTessLang_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not System.Windows.Controls.Button btn || btn.Tag is not string code) return;

        btn.IsEnabled = false;
        btn.Content = "Đang tải...";
        PackDownloadProgress.Visibility = Visibility.Visible;
        PackDownloadProgress.Value = 0;

        try
        {
            var progress = new Progress<double>(pct => PackDownloadProgress.Value = pct);
            await _languagePackService.DownloadTessdataAsync(code, progress);

            var current = _settingsService.Current.TesseractLanguages
                .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            if (!current.Contains(code, StringComparer.OrdinalIgnoreCase))
            {
                current.Add(code);
                _settingsService.Current.TesseractLanguages = string.Join('+', current);
                _settingsService.SaveSettings();
            }

            RefreshOcrCatalog();
        }
        catch (Exception ex)
        {
            System.Windows.MessageBox.Show($"Không tải được gói '{code}': {ex.Message}", "LumiTrans", System.Windows.MessageBoxButton.OK, MessageBoxImage.Warning);
            btn.IsEnabled = true;
            btn.Content = "⬇ Tải";
        }
        finally
        {
            PackDownloadProgress.Visibility = Visibility.Collapsed;
        }
    }

    private void OpenWinLangSettings_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:regionlanguage") { UseShellExecute = true });
        }
        catch { }
    }

    private void CopyWinOcrCmd_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Windows.Clipboard.SetText("Add-WindowsCapability -Online -Name \"Language.OCR~~~vi-VN~0.0.1.0\"");
            System.Windows.MessageBox.Show("Đã copy lệnh PowerShell (chạy bằng Admin để cài gói OCR Tiếng Việt cho Windows 11).", "LumiTrans");
        }
        catch { }
    }

    private void FluentWindow_Closing(object sender, CancelEventArgs e)
    {
        StopRecordingHotkey();
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
        }
    }
}
