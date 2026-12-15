using System.Drawing;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using LumiTrans.Models;
using LumiTrans.Services;
using SkiaSharp;
using WpfColor = System.Windows.Media.Color;
using WpfPoint = System.Windows.Point;
using WpfRect = System.Windows.Rect;

namespace LumiTrans.Views;

public partial class LensOverlayWindow : Window
{
    private sealed class SelectableWordVisual
    {
        public required OcrWordItem Word { get; init; }
        public required Border HighlightBorder { get; init; }
        public bool IsSelected { get; set; }
    }

    private readonly SettingsService _settingsService;
    private readonly LanguagePackService _languagePackService;
    private readonly OcrService _ocrService;
    private readonly TranslationService _translationService;
    private readonly Action _rescanCallback;

    private readonly Bitmap _cropBitmap;
    private readonly SKBitmap _cropSkBitmap;
    private readonly Int32Rect _physicalRect;
    private readonly double _dpiScale;

    private LensToolbarWindow? _toolbarWindow;
    private OcrResultData? _ocrResult;
    private readonly List<Border> _translatedBlockBorders = new();
    private readonly List<SelectableWordVisual> _wordVisuals = new();

    private double _currentOpacity;
    private bool _isDragSelecting;
    private WpfPoint _dragStart;
    private CancellationTokenSource? _cts;

    public LensOverlayWindow(
        Bitmap cropBitmap,
        Int32Rect physicalRect,
        double dpiScale,
        SettingsService settingsService,
        LanguagePackService languagePackService,
        OcrService ocrService,
        TranslationService translationService,
        Action rescanCallback)
    {
        InitializeComponent();

        _cropBitmap = cropBitmap;
        _cropSkBitmap = ScreenCaptureService.ToSKBitmap(cropBitmap);
        _physicalRect = physicalRect;
        _dpiScale = dpiScale;
        _settingsService = settingsService;
        _languagePackService = languagePackService;
        _ocrService = ocrService;
        _translationService = translationService;
        _rescanCallback = rescanCallback;
        _currentOpacity = _settingsService.Current.DefaultLensOverlayOpacity;

        double dipW = physicalRect.Width / dpiScale;
        double dipH = physicalRect.Height / dpiScale;

        CapturedImage.Source = ScreenCaptureService.ToBitmapSource(cropBitmap);
        OverlayStage.Width = dipW;
        OverlayStage.Height = dipH;
        TranslatedCanvas.Width = dipW;
        TranslatedCanvas.Height = dipH;
        SelectionCanvas.Width = dipW;
        SelectionCanvas.Height = dipH;

        Loaded += LensOverlayWindow_Loaded;
        Closed += (_, _) =>
        {
            _cts?.Cancel();
            try { _toolbarWindow?.Close(); } catch { }
            _cropSkBitmap.Dispose();
            _cropBitmap.Dispose();
        };
    }

    private List<OcrLangOption> BuildOcrLangOptions()
    {
        var options = new List<OcrLangOption>
        {
            new() { Code = "auto", DisplayName = "🌐 Tự động (Đa ngôn ngữ)" },
            new() { Code = "vie+eng", DisplayName = "Việt + Anh" }
        };

        foreach (var item in _languagePackService.GetCatalogStatus())
        {
            string suffix = item.IsInstalled ? "" : " (tải)";
            options.Add(new OcrLangOption
            {
                Code = item.Code,
                DisplayName = $"{item.DisplayName}{suffix}"
            });
        }
        return options;
    }

    private async void LensOverlayWindow_Loaded(object sender, RoutedEventArgs e)
    {
        // Keep scanned content at exact captured position on screen
        Left = _physicalRect.X / _dpiScale;
        Top = _physicalRect.Y / _dpiScale;

        // Dock toolbar at the top of the monitor
        _toolbarWindow = new LensToolbarWindow(
            this,
            _physicalRect,
            _dpiScale,
            BuildOcrLangOptions(),
            "auto",
            _settingsService.Current.TargetLanguage,
            _currentOpacity);
        _toolbarWindow.Show();

        Activate();
        await ProcessOcrAndTranslateAsync("auto");
    }

    private async Task ProcessOcrAndTranslateAsync(string? overrideOcrLang = "auto")
    {
        _cts?.Cancel();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        StatusBanner.Visibility = Visibility.Visible;
        StatusText.Text = "Đang nhận diện chữ...";
        TranslatedCanvas.Children.Clear();
        _translatedBlockBorders.Clear();
        ClearWordVisuals();

        try
        {
            if (!string.IsNullOrWhiteSpace(overrideOcrLang) &&
                !string.Equals(overrideOcrLang, "auto", StringComparison.OrdinalIgnoreCase) &&
                !overrideOcrLang.Contains('+') &&
                !_languagePackService.IsInstalled(overrideOcrLang))
            {
                StatusText.Text = $"Đang tải gói ngôn ngữ {overrideOcrLang}...";
                await _languagePackService.DownloadTessdataAsync(overrideOcrLang, ct: ct);
                StatusText.Text = "Đang nhận diện chữ...";
            }

            _ocrResult = await _ocrService.RecognizeAsync(_cropSkBitmap, _dpiScale, overrideOcrLang, ct);
            if (ct.IsCancellationRequested) return;

            if (_ocrResult.Blocks.Count == 0)
            {
                StatusText.Text = "Không tìm thấy chữ trong vùng đã chọn.";
                OriginalFullBox.Text = string.Empty;
                TranslatedFullBox.Text = string.Empty;
                await Task.Delay(1800, ct);
                StatusBanner.Visibility = Visibility.Collapsed;
                return;
            }

            StatusText.Text = $"Đang dịch {_ocrResult.Blocks.Count} dòng...";
            string targetLang = _settingsService.Current.TargetLanguage;
            string sourceHint = string.IsNullOrWhiteSpace(_ocrResult.DetectedLanguage) ? "auto" : _ocrResult.DetectedLanguage;
            await _translationService.TranslateBlocksAsync(_ocrResult.Blocks, sourceHint, targetLang, ct);
            if (ct.IsCancellationRequested) return;

            _ocrResult.FullTranslatedText = string.Join(
                Environment.NewLine,
                _ocrResult.Blocks.Select(b => b.TranslatedText));

            EngineLabel.Text = $"Gốc ({_ocrResult.EngineUsed})";
            OriginalFullBox.Text = _ocrResult.FullOriginalText;
            TranslatedFullBox.Text = _ocrResult.FullTranslatedText;

            RenderTranslatedBlocks(_ocrResult.Blocks);
            RenderSelectableWordLayer(_ocrResult.Blocks);

            StatusBanner.Visibility = Visibility.Collapsed;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusText.Text = $"Lỗi: {ex.Message}";
        }
    }

    private void RenderTranslatedBlocks(List<OcrBlockItem> blocks)
    {
        TranslatedCanvas.Children.Clear();
        _translatedBlockBorders.Clear();

        var font = new System.Windows.Media.FontFamily(_settingsService.Current.PreferredOverlayFont + ", Segoe UI, Arial");

        foreach (var block in blocks)
        {
            var bgColor = block.SampledBackgroundColor;
            var fgColor = block.ContrastForegroundColor;
            double boldFontSize = Math.Clamp(block.Bounds.Height * 0.84, 12.0, 32.0);

            var textBlock = new TextBlock
            {
                Text = block.TranslatedText,
                Foreground = new SolidColorBrush(fgColor),
                FontFamily = font,
                FontSize = boldFontSize,
                FontWeight = FontWeights.SemiBold,
                TextWrapping = TextWrapping.Wrap,
                VerticalAlignment = VerticalAlignment.Center
            };

            var viewbox = new Viewbox
            {
                StretchDirection = StretchDirection.DownOnly,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = System.Windows.HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Child = textBlock
            };

            var card = new Border
            {
                Width = Math.Max(block.Bounds.Width + 4, 20),
                Height = Math.Max(block.Bounds.Height + 2, 16),
                Background = new SolidColorBrush(WpfColor.FromArgb((byte)(_currentOpacity * 255), bgColor.R, bgColor.G, bgColor.B)),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(2),
                Padding = new Thickness(2, 0, 2, 0),
                Cursor = System.Windows.Input.Cursors.Hand,
                Child = viewbox,
                ToolTip = $"Gốc: {block.OriginalText}"
            };

            card.MouseLeftButtonUp += (_, e) =>
            {
                CopyToClipboardWithToast(block.TranslatedText, "Đã copy dòng dịch");
                e.Handled = true;
            };
            card.MouseRightButtonUp += (_, e) =>
            {
                CopyToClipboardWithToast(block.OriginalText, "Đã copy chữ gốc");
                e.Handled = true;
            };

            Canvas.SetLeft(card, Math.Max(0, block.Bounds.X - 2));
            Canvas.SetTop(card, Math.Max(0, block.Bounds.Y - 2));
            TranslatedCanvas.Children.Add(card);
            _translatedBlockBorders.Add(card);
        }
    }

    private void ClearWordVisuals()
    {
        foreach (var item in _wordVisuals)
            SelectionCanvas.Children.Remove(item.HighlightBorder);
        _wordVisuals.Clear();
    }

    private void RenderSelectableWordLayer(List<OcrBlockItem> blocks)
    {
        ClearWordVisuals();

        foreach (var block in blocks)
        {
            var words = block.Words.Count > 0
                ? block.Words
                : new List<OcrWordItem> { new() { Text = block.OriginalText, Bounds = block.Bounds } };

            foreach (var word in words)
            {
                var highlight = new Border
                {
                    Width = Math.Max(4, word.Bounds.Width + 2),
                    Height = Math.Max(8, word.Bounds.Height + 2),
                    Background = new SolidColorBrush(WpfColor.FromArgb(32, 96, 205, 255)),
                    BorderBrush = new SolidColorBrush(WpfColor.FromArgb(80, 96, 205, 255)),
                    BorderThickness = new Thickness(0.6),
                    CornerRadius = new CornerRadius(2),
                    ToolTip = word.Text,
                    IsHitTestVisible = false
                };

                Canvas.SetLeft(highlight, Math.Max(0, word.Bounds.X - 1));
                Canvas.SetTop(highlight, Math.Max(0, word.Bounds.Y - 1));
                SelectionCanvas.Children.Add(highlight);

                _wordVisuals.Add(new SelectableWordVisual
                {
                    Word = word,
                    HighlightBorder = highlight,
                    IsSelected = false
                });
            }
        }
    }

    private void SelectionCanvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDragSelecting = true;
        _dragStart = e.GetPosition(SelectionCanvas);
        DragSelectBox.Visibility = Visibility.Visible;
        Canvas.SetLeft(DragSelectBox, _dragStart.X);
        Canvas.SetTop(DragSelectBox, _dragStart.Y);
        DragSelectBox.Width = 0;
        DragSelectBox.Height = 0;
        SelectionCanvas.CaptureMouse();
    }

    private void SelectionCanvas_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isDragSelecting) return;

        var pos = e.GetPosition(SelectionCanvas);
        var selRect = new WpfRect(
            Math.Min(_dragStart.X, pos.X),
            Math.Min(_dragStart.Y, pos.Y),
            Math.Abs(pos.X - _dragStart.X),
            Math.Abs(pos.Y - _dragStart.Y));

        Canvas.SetLeft(DragSelectBox, selRect.X);
        Canvas.SetTop(DragSelectBox, selRect.Y);
        DragSelectBox.Width = selRect.Width;
        DragSelectBox.Height = selRect.Height;

        UpdateWordSelection(selRect);
    }

    private void SelectionCanvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDragSelecting) return;
        _isDragSelecting = false;
        SelectionCanvas.ReleaseMouseCapture();
        DragSelectBox.Visibility = Visibility.Collapsed;

        var pos = e.GetPosition(SelectionCanvas);
        var selRect = new WpfRect(
            Math.Min(_dragStart.X, pos.X),
            Math.Min(_dragStart.Y, pos.Y),
            Math.Abs(pos.X - _dragStart.X),
            Math.Abs(pos.Y - _dragStart.Y));

        if (selRect.Width < 5 && selRect.Height < 5)
            selRect = new WpfRect(pos.X - 2, pos.Y - 2, 4, 4);

        UpdateWordSelection(selRect);

        string selectedText = GetSelectedWordsText();
        if (!string.IsNullOrWhiteSpace(selectedText))
            CopyToClipboardWithToast(selectedText, $"Đã copy: \"{Truncate(selectedText, 32)}\"");
    }

    private void UpdateWordSelection(WpfRect selRect)
    {
        foreach (var item in _wordVisuals)
        {
            bool hit = item.Word.Bounds.IntersectsWith(selRect);
            item.IsSelected = hit;
            item.HighlightBorder.Background = hit
                ? new SolidColorBrush(WpfColor.FromArgb(120, 0, 120, 212))
                : new SolidColorBrush(WpfColor.FromArgb(32, 96, 205, 255));
            item.HighlightBorder.BorderBrush = hit
                ? new SolidColorBrush(WpfColor.FromRgb(96, 205, 255))
                : new SolidColorBrush(WpfColor.FromArgb(80, 96, 205, 255));
        }
    }

    private string GetSelectedWordsText()
    {
        var selected = _wordVisuals.Where(w => w.IsSelected).Select(w => w.Word).ToList();
        if (selected.Count == 0) return string.Empty;

        var ordered = selected
            .OrderBy(w => Math.Round(w.Bounds.Y / Math.Max(8, w.Bounds.Height * 0.7)))
            .ThenBy(w => w.Bounds.X)
            .ToList();

        return string.Join(" ", ordered.Select(w => w.Text));
    }

    // Methods invoked by LensToolbarWindow
    public void SetViewMode(bool showTranslated)
    {
        TranslatedCanvas.Visibility = showTranslated ? Visibility.Visible : Visibility.Collapsed;
        SelectionCanvas.Visibility = showTranslated ? Visibility.Collapsed : Visibility.Visible;
    }

    public void SetSidePanelVisible(bool visible)
    {
        SideTextPanel.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
    }

    public void SetOverlayOpacity(double opacity)
    {
        _currentOpacity = opacity;
        byte alpha = (byte)(opacity * 255);
        foreach (var border in _translatedBlockBorders)
        {
            if (border.Background is SolidColorBrush brush)
            {
                var c = brush.Color;
                border.Background = new SolidColorBrush(WpfColor.FromArgb(alpha, c.R, c.G, c.B));
            }
        }
    }

    public Task ChangeOcrLanguageAsync(string langCode) => ProcessOcrAndTranslateAsync(langCode);

    public async Task ChangeTargetLanguageAsync(string targetLang)
    {
        if (_ocrResult == null || _ocrResult.Blocks.Count == 0) return;

        _settingsService.Current.TargetLanguage = targetLang;
        _settingsService.SaveSettings();

        StatusBanner.Visibility = Visibility.Visible;
        StatusText.Text = "Đang dịch lại...";
        await _translationService.TranslateBlocksAsync(_ocrResult.Blocks, "auto", targetLang);
        _ocrResult.FullTranslatedText = string.Join(Environment.NewLine, _ocrResult.Blocks.Select(b => b.TranslatedText));
        TranslatedFullBox.Text = _ocrResult.FullTranslatedText;
        RenderTranslatedBlocks(_ocrResult.Blocks);
        StatusBanner.Visibility = Visibility.Collapsed;
    }

    public void CopyOriginalAll()
    {
        if (_ocrResult == null || string.IsNullOrWhiteSpace(_ocrResult.FullOriginalText)) return;
        CopyToClipboardWithToast(_ocrResult.FullOriginalText, "Đã copy toàn bộ văn bản gốc");
    }

    public void CopyTranslatedAll()
    {
        if (_ocrResult == null || string.IsNullOrWhiteSpace(_ocrResult.FullTranslatedText)) return;
        CopyToClipboardWithToast(_ocrResult.FullTranslatedText, "Đã copy toàn bộ bản dịch");
    }

    public void Rescan()
    {
        Close();
        _rescanCallback();
    }

    private void CopyOriginalAll_Click(object sender, RoutedEventArgs e) => CopyOriginalAll();

    private void CopyTranslatedAll_Click(object sender, RoutedEventArgs e) => CopyTranslatedAll();

    private void Window_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            Close();
            e.Handled = true;
        }
        else if (e.Key == Key.C && Keyboard.Modifiers == ModifierKeys.Control && SelectionCanvas.Visibility == Visibility.Visible)
        {
            string sel = GetSelectedWordsText();
            if (!string.IsNullOrWhiteSpace(sel))
                CopyToClipboardWithToast(sel, "Đã copy vùng chữ gốc");
            e.Handled = true;
        }
    }

    private async void CopyToClipboardWithToast(string text, string message)
    {
        try
        {
            System.Windows.Clipboard.SetText(text);
            ToastText.Text = message;
            ToastBanner.Visibility = Visibility.Visible;
            await Task.Delay(1700);
            ToastBanner.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "...";
}
