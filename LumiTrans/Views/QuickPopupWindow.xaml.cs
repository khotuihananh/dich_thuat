using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LumiTrans.Models;
using LumiTrans.Services;

namespace LumiTrans.Views;

public partial class QuickPopupWindow : Window
{
    private readonly SettingsService _settingsService;
    private readonly TranslationService _translationService;
    private readonly Action<string, string>? _openInHubCallback;

    private string _currentSourceText = string.Empty;
    private string _detectedSourceLang = "auto";
    private string _currentTranslation = string.Empty;
    private bool _isInitializingCombo = true;
    private CancellationTokenSource? _cts;

    public bool IsPinned => PinButton.IsChecked == true;

    public sealed class DictionaryEntryView
    {
        public string PartOfSpeech { get; set; } = string.Empty;
        public string TermsDisplay { get; set; } = string.Empty;
    }

    public QuickPopupWindow(
        SettingsService settingsService,
        TranslationService translationService,
        Action<string, string>? openInHubCallback = null)
    {
        InitializeComponent();
        _settingsService = settingsService;
        _translationService = translationService;
        _openInHubCallback = openInHubCallback;

        TargetLangCombo.ItemsSource = TranslationService.SupportedTargetLanguages;
        TargetLangCombo.SelectedValue = _settingsService.Current.TargetLanguage;

        // Restore saved popup size
        Width = Math.Clamp(_settingsService.Current.QuickPopupWidth, MinWidth, MaxWidth);
        Height = Math.Clamp(_settingsService.Current.QuickPopupHeight, MinHeight, MaxHeight);

        _isInitializingCombo = false;
    }

    public async Task ShowAndTranslateAsync(string sourceText, NativeMethods.POINT physicalCursorPos)
    {
        _currentSourceText = sourceText;
        SourceTextBox.Text = sourceText;
        TranslatedTextBox.Text = "Đang dịch...";
        PhoneticText.Visibility = Visibility.Collapsed;
        DictionaryList.Visibility = Visibility.Collapsed;
        CopyBtn.Content = "📋 Copy";

        _isInitializingCombo = true;
        TargetLangCombo.SelectedValue = _settingsService.Current.TargetLanguage;
        _isInitializingCombo = false;

        PositionNearCursor(physicalCursorPos);
        if (!IsVisible)
            Show();
        Activate();

        await RunTranslationAsync(allowAutoReverse: true);
    }

    private void PositionNearCursor(NativeMethods.POINT pt)
    {
        double dpi = NativeMethods.GetDpiScaleAtPoint(pt.X, pt.Y);
        var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point(pt.X, pt.Y));
        var workArea = screen.WorkingArea;

        double workLeft = workArea.Left / dpi;
        double workTop = workArea.Top / dpi;
        double workRight = workArea.Right / dpi;
        double workBottom = workArea.Bottom / dpi;

        double targetX = (pt.X / dpi) + 12;
        double targetY = (pt.Y / dpi) + 18;

        double estimatedWidth = Width;
        double estimatedHeight = Height;

        if (targetX + estimatedWidth > workRight - 8)
            targetX = Math.Max(workLeft + 8, (pt.X / dpi) - estimatedWidth - 8);
        if (targetY + estimatedHeight > workBottom - 8)
            targetY = Math.Max(workTop + 8, (pt.Y / dpi) - estimatedHeight - 14);

        Left = targetX;
        Top = targetY;
    }

    private async Task RunTranslationAsync(bool allowAutoReverse = true)
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        LoadingBar.Visibility = Visibility.Visible;
        try
        {
            string targetLang = TargetLangCombo.SelectedValue as string ?? _settingsService.Current.TargetLanguage;
            var result = await _translationService.TranslateAsync(_currentSourceText, "auto", targetLang, ct, allowAutoReverse);
            if (ct.IsCancellationRequested) return;

            if (result.Success)
            {
                _detectedSourceLang = result.DetectedSourceLanguage;
                _currentTranslation = result.TranslatedText;

                SourceLangBadge.Text = result.DetectedSourceLanguage.ToUpperInvariant();
                _isInitializingCombo = true;
                TargetLangCombo.SelectedValue = result.TargetLanguage;
                _isInitializingCombo = false;

                TranslatedTextBox.Text = result.TranslatedText;
                ProviderBadge.Text = result.ProviderName;

                if (!string.IsNullOrWhiteSpace(result.Phonetic))
                {
                    PhoneticText.Text = $"/{result.Phonetic}/";
                    PhoneticText.Visibility = Visibility.Visible;
                }
                else
                {
                    PhoneticText.Visibility = Visibility.Collapsed;
                }

                if (result.DictionaryEntries.Count > 0)
                {
                    DictionaryList.ItemsSource = result.DictionaryEntries.Select(d => new DictionaryEntryView
                    {
                        PartOfSpeech = string.IsNullOrWhiteSpace(d.PartOfSpeech) ? "Nghĩa" : d.PartOfSpeech,
                        TermsDisplay = string.Join(", ", d.Terms)
                    }).ToList();
                    DictionaryList.Visibility = Visibility.Visible;
                }
                else
                {
                    DictionaryList.Visibility = Visibility.Collapsed;
                }

                if (_settingsService.Current.AutoCopyTranslation && !string.IsNullOrWhiteSpace(result.TranslatedText))
                {
                    try { System.Windows.Clipboard.SetText(result.TranslatedText); } catch { }
                }
            }
            else
            {
                TranslatedTextBox.Text = result.ErrorMessage ?? "Không thể dịch văn bản này.";
            }
        }
        catch (OperationCanceledException) { }
        finally
        {
            LoadingBar.Visibility = Visibility.Collapsed;
        }
    }

    private async void TargetLangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializingCombo || string.IsNullOrWhiteSpace(_currentSourceText)) return;
        if (TargetLangCombo.SelectedValue is string code)
        {
            _settingsService.Current.TargetLanguage = code;
            _settingsService.SaveSettings();
            await RunTranslationAsync(allowAutoReverse: false);
        }
    }

    private void Window_Deactivated(object? sender, EventArgs e)
    {
        if (!IsPinned && IsVisible)
            Hide();
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            PinButton.IsChecked = false;
            Hide();
            e.Handled = true;
        }
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is FrameworkElement fe &&
            fe is not System.Windows.Controls.Primitives.TextBoxBase && fe is not System.Windows.Controls.Button)
        {
            try { DragMove(); } catch { }
        }
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        PinButton.ToolTip = IsPinned ? "Bỏ ghim" : "Ghim cửa sổ (không tự đóng)";
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e)
    {
        PinButton.IsChecked = false;
        Hide();
    }

    private async void CopyTranslation_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentTranslation)) return;
        try
        {
            System.Windows.Clipboard.SetText(_currentTranslation);
            CopyBtn.Content = "✓ Đã copy";
            await Task.Delay(1500);
            CopyBtn.Content = "📋 Copy";
        }
        catch { }
    }

    private async void SpeakSource_Click(object sender, RoutedEventArgs e)
    {
        await _translationService.SpeakAsync(_currentSourceText, _detectedSourceLang);
    }

    private async void SpeakTarget_Click(object sender, RoutedEventArgs e)
    {
        string tl = TargetLangCombo.SelectedValue as string ?? _settingsService.Current.TargetLanguage;
        await _translationService.SpeakAsync(_currentTranslation, tl);
    }

    private void OpenHub_Click(object sender, RoutedEventArgs e)
    {
        PinButton.IsChecked = false;
        Hide();
        _openInHubCallback?.Invoke(_currentSourceText, _currentTranslation);
    }

    private void ResizeRight_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
    }

    private void ResizeLeft_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        double newWidth = Math.Clamp(Width - e.HorizontalChange, MinWidth, MaxWidth);
        double delta = Width - newWidth;
        Width = newWidth;
        Left += delta;
    }

    private void ResizeBottom_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, MaxHeight);
    }

    private void ResizeTop_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        double newHeight = Math.Clamp(Height - e.VerticalChange, MinHeight, MaxHeight);
        double delta = Height - newHeight;
        Height = newHeight;
        Top += delta;
    }

    private void ResizeBottomRight_DragDelta(object sender, System.Windows.Controls.Primitives.DragDeltaEventArgs e)
    {
        Width = Math.Clamp(Width + e.HorizontalChange, MinWidth, MaxWidth);
        Height = Math.Clamp(Height + e.VerticalChange, MinHeight, MaxHeight);
    }

    private void Resize_DragCompleted(object sender, System.Windows.Controls.Primitives.DragCompletedEventArgs e)
    {
        _settingsService.Current.QuickPopupWidth = Width;
        _settingsService.Current.QuickPopupHeight = Height;
        _settingsService.SaveSettings();
    }
}
