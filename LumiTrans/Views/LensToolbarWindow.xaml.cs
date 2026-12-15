using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LumiTrans.Services;

namespace LumiTrans.Views;

public sealed class OcrLangOption
{
    public string Code { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
}

public partial class LensToolbarWindow : Window
{
    private readonly LensOverlayWindow _overlay;
    private readonly Int32Rect _physicalRect;
    private readonly double _dpiScale;
    private bool _isInitializing = true;

    public LensToolbarWindow(
        LensOverlayWindow overlay,
        Int32Rect physicalRect,
        double dpiScale,
        List<OcrLangOption> ocrOptions,
        string selectedOcrLang,
        string selectedTargetLang,
        double initialOpacity)
    {
        InitializeComponent();
        _overlay = overlay;
        _physicalRect = physicalRect;
        _dpiScale = dpiScale;

        OcrLangCombo.ItemsSource = ocrOptions;
        OcrLangCombo.SelectedValue = selectedOcrLang;
        if (OcrLangCombo.SelectedIndex < 0 && ocrOptions.Count > 0)
            OcrLangCombo.SelectedIndex = 0;

        TargetLangCombo.ItemsSource = TranslationService.SupportedTargetLanguages;
        TargetLangCombo.SelectedValue = selectedTargetLang;
        OpacitySlider.Value = initialOpacity;

        _isInitializing = false;
        Loaded += LensToolbarWindow_Loaded;
    }

    private void LensToolbarWindow_Loaded(object sender, RoutedEventArgs e)
    {
        var screen = System.Windows.Forms.Screen.FromPoint(
            new System.Drawing.Point(_physicalRect.X, _physicalRect.Y));

        double workLeft = screen.WorkingArea.Left / _dpiScale;
        double workTop = screen.WorkingArea.Top / _dpiScale;
        double workWidth = screen.WorkingArea.Width / _dpiScale;

        // Dock at top-center of the active monitor
        Left = workLeft + Math.Max(8, (workWidth - ActualWidth) / 2);
        Top = workTop + 6;
    }

    private void ModeToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _isInitializing) return;
        _overlay.SetViewMode(ModeTranslatedBtn.IsChecked == true);
    }

    private void SidePanelToggle_Click(object sender, RoutedEventArgs e)
    {
        _overlay.SetSidePanelVisible(SidePanelToggle.IsChecked == true);
    }

    private void CopyOriginalAll_Click(object sender, RoutedEventArgs e) => _overlay.CopyOriginalAll();

    private void CopyTranslatedAll_Click(object sender, RoutedEventArgs e) => _overlay.CopyTranslatedAll();

    private async void OcrLangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (OcrLangCombo.SelectedValue is string lang)
            await _overlay.ChangeOcrLanguageAsync(lang);
    }

    private async void TargetLangCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isInitializing) return;
        if (TargetLangCombo.SelectedValue is string tl)
            await _overlay.ChangeTargetLanguageAsync(tl);
    }

    private void OpacitySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isInitializing || !IsLoaded) return;
        _overlay.SetOverlayOpacity(OpacitySlider.Value);
    }

    private void Rescan_Click(object sender, RoutedEventArgs e) => _overlay.Rescan();

    private void Close_Click(object sender, RoutedEventArgs e) => _overlay.Close();

    private void Border_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed && e.OriginalSource is FrameworkElement fe &&
            fe is not System.Windows.Controls.Primitives.ButtonBase &&
            fe is not System.Windows.Controls.ComboBox &&
            fe is not Slider)
        {
            try { DragMove(); } catch { }
        }
    }

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _overlay.Close();
            e.Handled = true;
        }
    }
}
