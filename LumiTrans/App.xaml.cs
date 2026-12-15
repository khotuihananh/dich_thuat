using System.Drawing;
using System.Drawing.Drawing2D;
using System.Windows;
using LumiTrans.Services;
using LumiTrans.Views;
using Wpf.Ui.Appearance;

namespace LumiTrans;

public partial class App : System.Windows.Application
{
    private SettingsService _settingsService = null!;
    private LanguagePackService _languagePackService = null!;
    private OcrService _ocrService = null!;
    private TranslationService _translationService = null!;
    private TextCaptureService _textCaptureService = null!;
    private ScreenCaptureService _screenCaptureService = null!;
    private InputHookService _inputHookService = null!;

    private MainWindow _mainWindow = null!;
    private QuickPopupWindow? _quickPopup;
    private System.Windows.Forms.NotifyIcon? _trayIcon;
    private Icon? _generatedTrayIcon;

    private readonly List<LensSnipWindow> _activeSnipWindows = new();
    private Bitmap? _frozenVirtualScreenBmp;
    private Rectangle _frozenVirtualBounds;
    private bool _isSnipping;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _settingsService = new SettingsService();
        ApplicationThemeManager.Apply(
            _settingsService.Current.DarkTheme ? ApplicationTheme.Dark : ApplicationTheme.Light);

        _languagePackService = new LanguagePackService(_settingsService);
        _ocrService = new OcrService(_settingsService, _languagePackService);
        _translationService = new TranslationService(_settingsService);
        _textCaptureService = new TextCaptureService(_settingsService);
        _screenCaptureService = new ScreenCaptureService();
        _inputHookService = new InputHookService(_settingsService);

        _mainWindow = new MainWindow(
            _settingsService,
            _languagePackService,
            _translationService,
            _inputHookService,
            () => StartLensSnip());

        _inputHookService.QuickTranslateRequested += OnQuickTranslateRequested;
        _inputHookService.LensSnipRequested += () => Dispatcher.Invoke(StartLensSnip);
        _inputHookService.Start();

        InitializeTrayIcon();

        bool startMinimized = e.Args.Any(a => string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase));
        if (!startMinimized)
        {
            _mainWindow.ShowAndFocus();
        }
    }

    private void InitializeTrayIcon()
    {
        _generatedTrayIcon = CreateBadgeIcon();
        _trayIcon = new System.Windows.Forms.NotifyIcon
        {
            Icon = _generatedTrayIcon,
            Text = "LumiTrans — Dịch nhanh & Screen Lens",
            Visible = true
        };

        var menu = new System.Windows.Forms.ContextMenuStrip();
        menu.Items.Add("Mở LumiTrans Hub", null, (_, _) => Dispatcher.Invoke(() => _mainWindow.ShowAndFocus()));
        menu.Items.Add("Quét màn hình (Lens)", null, (_, _) => Dispatcher.Invoke(StartLensSnip));

        var pauseItem = new System.Windows.Forms.ToolStripMenuItem("Tạm dừng phím tắt");
        pauseItem.Click += (_, _) =>
        {
            _inputHookService.IsPaused = !_inputHookService.IsPaused;
            pauseItem.Checked = _inputHookService.IsPaused;
        };
        menu.Items.Add(pauseItem);
        menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
        menu.Items.Add("Thoát", null, (_, _) => ExitApplication());

        _trayIcon.ContextMenuStrip = menu;
        _trayIcon.DoubleClick += (_, _) => Dispatcher.Invoke(() => _mainWindow.ShowAndFocus());
    }

    private static Icon CreateBadgeIcon()
    {
        try
        {
            var streamInfo = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
            if (streamInfo != null)
            {
                return new Icon(streamInfo.Stream, new System.Drawing.Size(32, 32));
            }
        }
        catch { }

        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            using var brush = new LinearGradientBrush(
                new Rectangle(0, 0, 32, 32),
                Color.FromArgb(14, 165, 233),
                Color.FromArgb(124, 58, 237),
                45f);
            g.FillEllipse(brush, 1, 1, 30, 30);
        }
        return Icon.FromHandle(bmp.GetHicon());
    }

    private async void OnQuickTranslateRequested(NativeMethods.POINT cursorPos)
    {
        string captured = await _textCaptureService.CaptureSelectedTextAsync();
        if (string.IsNullOrWhiteSpace(captured))
            return;

        await Dispatcher.InvokeAsync(async () =>
        {
            _quickPopup ??= new QuickPopupWindow(
                _settingsService,
                _translationService,
                (src, dst) => _mainWindow.OpenWithText(src, dst));

            await _quickPopup.ShowAndTranslateAsync(captured, cursorPos);
        });
    }

    public void StartLensSnip()
    {
        if (_isSnipping) return;
        _isSnipping = true;

        try
        {
            _frozenVirtualScreenBmp?.Dispose();
            _frozenVirtualScreenBmp = _screenCaptureService.CaptureVirtualScreenBitmap(out _frozenVirtualBounds);

            foreach (var screen in System.Windows.Forms.Screen.AllScreens)
            {
                var bounds = screen.Bounds;
                var relRect = new Rectangle(
                    bounds.Left - _frozenVirtualBounds.Left,
                    bounds.Top - _frozenVirtualBounds.Top,
                    bounds.Width,
                    bounds.Height);

                using var monBmp = _frozenVirtualScreenBmp.Clone(relRect, _frozenVirtualScreenBmp.PixelFormat);
                var snipWin = new LensSnipWindow(bounds, monBmp, OnSnipCompleted, OnSnipCancelled);
                _activeSnipWindows.Add(snipWin);
                snipWin.Show();
            }
        }
        catch
        {
            CloseSnipWindows();
            _frozenVirtualScreenBmp?.Dispose();
            _frozenVirtualScreenBmp = null;
            _isSnipping = false;
        }
    }

    private void OnSnipCompleted(Int32Rect physicalRect, double dpiScale)
    {
        CloseSnipWindows();
        var fullBmp = _frozenVirtualScreenBmp;
        _frozenVirtualScreenBmp = null;
        _isSnipping = false;

        if (fullBmp == null) return;

        try
        {
            var cropBmp = ScreenCaptureService.CropScreenBitmap(fullBmp, _frozenVirtualBounds, physicalRect);
            fullBmp.Dispose();

            var overlay = new LensOverlayWindow(
                cropBmp,
                physicalRect,
                dpiScale,
                _settingsService,
                _languagePackService,
                _ocrService,
                _translationService,
                () => Dispatcher.Invoke(StartLensSnip));
            overlay.Show();
        }
        catch
        {
            fullBmp.Dispose();
        }
    }

    private void OnSnipCancelled()
    {
        CloseSnipWindows();
        _frozenVirtualScreenBmp?.Dispose();
        _frozenVirtualScreenBmp = null;
        _isSnipping = false;
    }

    private void CloseSnipWindows()
    {
        foreach (var w in _activeSnipWindows)
        {
            try { w.Close(); } catch { }
        }
        _activeSnipWindows.Clear();
    }

    private void ExitApplication()
    {
        _inputHookService.Dispose();
        _ocrService.Dispose();
        if (_trayIcon != null)
        {
            _trayIcon.Visible = false;
            _trayIcon.Dispose();
        }
        _generatedTrayIcon?.Dispose();
        _mainWindow.PrepareForExit();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _inputHookService?.Dispose();
        _ocrService?.Dispose();
        base.OnExit(e);
    }
}
