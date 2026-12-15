using System.IO;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Windows;
using LumiTrans.Models;
using RapidOcrNet;
using SkiaSharp;
using Tesseract;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Ocr;

namespace LumiTrans.Services;

public sealed class OcrService : IDisposable
{
    private readonly SettingsService _settingsService;
    private readonly LanguagePackService _languagePackService;
    private RapidOcr? _rapidOcr;
    private readonly object _rapidLock = new();

    public OcrService(SettingsService settingsService, LanguagePackService languagePackService)
    {
        _settingsService = settingsService;
        _languagePackService = languagePackService;
    }

    public async Task<OcrResultData> RecognizeAsync(
        SKBitmap sourceBitmap,
        double dpiScale,
        string? overrideTessLangs = null,
        CancellationToken ct = default)
    {
        var engineChoice = _settingsService.Current.OcrEngine;

        OcrResultData result = engineChoice switch
        {
            OcrEngineType.WindowsOcr => await RunWindowsOcrAsync(sourceBitmap, dpiScale),
            OcrEngineType.RapidOcr => await Task.Run(() => RunRapidOcr(sourceBitmap, dpiScale), ct),
            OcrEngineType.Tesseract => await Task.Run(() => RunTesseractOcr(sourceBitmap, dpiScale, overrideTessLangs), ct),
            _ => await RunAutoOcrAsync(sourceBitmap, dpiScale, overrideTessLangs, ct)
        };

        // Enrich every block with adaptive background color and NFC normalization
        foreach (var block in result.Blocks)
        {
            block.OriginalText = NormalizeText(block.OriginalText);
            var pixelRect = new System.Windows.Rect(
                block.Bounds.X * dpiScale,
                block.Bounds.Y * dpiScale,
                block.Bounds.Width * dpiScale,
                block.Bounds.Height * dpiScale);

            var (bg, fg) = ScreenCaptureService.SampleBoxColors(sourceBitmap, pixelRect);
            block.SampledBackgroundColor = bg;
            block.ContrastForegroundColor = fg;
            block.SuggestedFontSize = Math.Clamp(block.Bounds.Height * 0.76, 10.5, 28.0);
        }

        result.FullOriginalText = NormalizeText(
            string.Join(Environment.NewLine, result.Blocks.Select(b => b.OriginalText)));

        return result;
    }

    private async Task<OcrResultData> RunAutoOcrAsync(
        SKBitmap sourceBitmap,
        double dpiScale,
        string? overrideTessLangs,
        CancellationToken ct)
    {
        // Prefer Tesseract (includes full Vietnamese & multi-lang traineddata offline)
        var tessResult = await Task.Run(() => RunTesseractOcr(sourceBitmap, dpiScale, overrideTessLangs), ct);
        if (tessResult.Blocks.Count > 0)
            return tessResult;

        // Fallback to Windows OCR if Tesseract yielded no text
        var winResult = await RunWindowsOcrAsync(sourceBitmap, dpiScale);
        if (winResult.Blocks.Count > 0)
            return winResult;

        return await Task.Run(() => RunRapidOcr(sourceBitmap, dpiScale), ct);
    }

    private OcrResultData RunTesseractOcr(SKBitmap sourceBitmap, double dpiScale, string? overrideLangs)
    {
        string requestedLangs = string.IsNullOrWhiteSpace(overrideLangs)
            ? "auto"
            : overrideLangs;

        // Preprocess image once: upscale small screenshots, invert dark mode, add clean padding
        const int padding = 16;
        float upscale = (sourceBitmap.Width < 1200 || sourceBitmap.Height < 800) ? 2.0f : 1.0f;

        using var processed = PreprocessForTesseract(sourceBitmap, upscale, padding);
        using var ms = new MemoryStream();
        processed.Encode(ms, SKEncodedImageFormat.Png, 100);
        byte[] pngBytes = ms.ToArray();

        if (string.Equals(requestedLangs, "auto", StringComparison.OrdinalIgnoreCase))
        {
            return RunAutoMultiScriptTesseract(pngBytes, sourceBitmap.Width, sourceBitmap.Height, upscale, padding, dpiScale);
        }

        string activeLangs = _languagePackService.GetAvailableTesseractLangString(requestedLangs);
        return RunSingleTesseractPass(pngBytes, activeLangs, sourceBitmap.Width, sourceBitmap.Height, upscale, padding, dpiScale);
    }

    private OcrResultData RunAutoMultiScriptTesseract(
        byte[] pngBytes,
        int origWidth,
        int origHeight,
        float upscale,
        int padding,
        double dpiScale)
    {
        // Step 1: Try Latin/Vietnamese+English first (covers EN, VI, FR, DE, ES, etc.)
        string primaryLatin = _languagePackService.GetAvailableTesseractLangString(_settingsService.Current.TesseractLanguages);
        var bestResult = RunSingleTesseractPass(pngBytes, primaryLatin, origWidth, origHeight, upscale, padding, dpiScale);
        double bestScore = ScoreOcrResult(bestResult);

        // If Latin/Vietnamese OCR succeeded with high confidence & readable text, return immediately
        if (bestResult.Blocks.Count > 0 && bestScore >= 0.72)
        {
            bestResult.DetectedLanguage = "auto";
            return bestResult;
        }

        // Step 2: Try other installed script packs (Japanese, Chinese, Korean, Russian, Thai, etc.)
        var installed = _languagePackService.GetAllInstalledCodes()
            .Where(c => !string.Equals(c, "eng", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(c, "vie", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(c, "osd", StringComparison.OrdinalIgnoreCase))
            .ToList();

        // Prioritize major non-Latin scripts first
        string[] priorityOrder = { "jpn", "chi_sim", "kor", "chi_tra", "rus", "tha", "ara" };
        var orderedCandidates = installed
            .OrderBy(c =>
            {
                int idx = Array.IndexOf(priorityOrder, c.ToLowerInvariant());
                return idx >= 0 ? idx : 100;
            })
            .ToList();

        foreach (string langCode in orderedCandidates)
        {
            var candidate = RunSingleTesseractPass(pngBytes, langCode, origWidth, origHeight, upscale, padding, dpiScale);
            double score = ScoreOcrResult(candidate);
            if (score > bestScore)
            {
                bestScore = score;
                bestResult = candidate;
                bestResult.DetectedLanguage = MapTessToTranslateCode(langCode);
            }
        }

        return bestResult;
    }

    private static double ScoreOcrResult(OcrResultData data)
    {
        if (data.Blocks.Count == 0) return 0;

        double avgConf = data.Blocks.Average(b => b.Confidence);
        string joined = string.Concat(data.Blocks.Select(b => b.OriginalText)).Replace(" ", "");
        if (joined.Length == 0) return 0;

        int validChars = 0;
        foreach (char ch in joined)
        {
            if (char.IsLetterOrDigit(ch)) validChars++;
        }

        double validRatio = (double)validChars / joined.Length;
        return avgConf * (0.4 + 0.6 * validRatio);
    }

    private static string MapTessToTranslateCode(string tessCode) => tessCode.ToLowerInvariant() switch
    {
        "jpn" => "ja",
        "chi_sim" => "zh-CN",
        "chi_tra" => "zh-TW",
        "kor" => "ko",
        "rus" => "ru",
        "tha" => "th",
        "fra" => "fr",
        "deu" => "de",
        "spa" => "es",
        "ita" => "it",
        "por" => "pt",
        "ara" => "ar",
        "vie" => "vi",
        "eng" => "en",
        _ => "auto"
    };

    private OcrResultData RunSingleTesseractPass(
        byte[] pngBytes,
        string activeLangs,
        int origWidth,
        int origHeight,
        float upscale,
        int padding,
        double dpiScale)
    {
        string tessdataDir = _languagePackService.TessdataDir;
        using var engine = new TesseractEngine(tessdataDir, activeLangs, EngineMode.LstmOnly);
        engine.SetVariable("preserve_interword_spaces", "1");

        using var pix = Pix.LoadFromMemory(pngBytes);
        using var page = engine.Process(pix, PageSegMode.Auto);

        var blocks = new List<OcrBlockItem>();
        using var iter = page.GetIterator();
        iter.Begin();

        do
        {
            string? lineText = iter.GetText(PageIteratorLevel.TextLine);
            if (string.IsNullOrWhiteSpace(lineText))
                continue;

            if (!iter.TryGetBoundingBox(PageIteratorLevel.TextLine, out var lineRect))
                continue;

            string normalizedLine = NormalizeText(lineText);
            if (string.IsNullOrWhiteSpace(normalizedLine))
                continue;

            var block = new OcrBlockItem
            {
                OriginalText = normalizedLine,
                Confidence = iter.GetConfidence(PageIteratorLevel.TextLine) / 100f,
                Bounds = MapProcessedBoxToDip(lineRect, upscale, padding, dpiScale, origWidth, origHeight)
            };

            do
            {
                string? wordText = iter.GetText(PageIteratorLevel.Word);
                if (!string.IsNullOrWhiteSpace(wordText) &&
                    iter.TryGetBoundingBox(PageIteratorLevel.Word, out var wordRect))
                {
                    block.Words.Add(new OcrWordItem
                    {
                        Text = NormalizeText(wordText),
                        Confidence = iter.GetConfidence(PageIteratorLevel.Word) / 100f,
                        Bounds = MapProcessedBoxToDip(wordRect, upscale, padding, dpiScale, origWidth, origHeight)
                    });
                }

                if (iter.IsAtFinalOf(PageIteratorLevel.TextLine, PageIteratorLevel.Word))
                    break;
            } while (iter.Next(PageIteratorLevel.Word));

            if (block.Bounds.Width > 2 && block.Bounds.Height > 2)
                blocks.Add(block);
        } while (iter.Next(PageIteratorLevel.TextLine));

        return new OcrResultData
        {
            EngineUsed = $"Tesseract 5 ({activeLangs})",
            Blocks = blocks
        };
    }

    private static SKBitmap PreprocessForTesseract(SKBitmap src, float upscale, int padding)
    {
        // Detect whether image is predominantly dark (light text on dark background)
        double avgLum = EstimateAverageLuminance(src);
        bool invert = avgLum < 115.0;

        int scaledW = (int)Math.Round(src.Width * upscale);
        int scaledH = (int)Math.Round(src.Height * upscale);
        int outW = scaledW + padding * 2;
        int outH = scaledH + padding * 2;

        var dst = new SKBitmap(outW, outH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var canvas = new SKCanvas(dst);
        canvas.Clear(SKColors.White);

        using var paint = new SKPaint
        {
            IsAntialias = true
        };

        // Grayscale + optional invert + slight contrast boost color matrix
        float[] matrix = invert
            ? new[]
            {
                -0.35f, -0.70f, -0.15f, 0f, 1.08f,
                -0.35f, -0.70f, -0.15f, 0f, 1.08f,
                -0.35f, -0.70f, -0.15f, 0f, 1.08f,
                 0f,     0f,     0f,    1f, 0f
            }
            : new[]
            {
                0.33f, 0.65f, 0.13f, 0f, -0.05f,
                0.33f, 0.65f, 0.13f, 0f, -0.05f,
                0.33f, 0.65f, 0.13f, 0f, -0.05f,
                0f,    0f,    0f,    1f,  0f
            };
        paint.ColorFilter = SKColorFilter.CreateColorMatrix(matrix);

        using var img = SKImage.FromBitmap(src);
        var destRect = new SKRect(padding, padding, padding + scaledW, padding + scaledH);
        canvas.DrawImage(img, destRect, new SKSamplingOptions(SKCubicResampler.Mitchell), paint);
        return dst;
    }

    private static double EstimateAverageLuminance(SKBitmap bmp)
    {
        long sum = 0;
        int count = 0;
        int stepX = Math.Max(1, bmp.Width / 40);
        int stepY = Math.Max(1, bmp.Height / 40);

        for (int y = 0; y < bmp.Height; y += stepY)
        {
            for (int x = 0; x < bmp.Width; x += stepX)
            {
                var c = bmp.GetPixel(x, y);
                sum += (long)(0.299 * c.Red + 0.587 * c.Green + 0.114 * c.Blue);
                count++;
            }
        }
        return count == 0 ? 255.0 : (double)sum / count;
    }

    private static System.Windows.Rect MapProcessedBoxToDip(
        Tesseract.Rect r,
        float upscale,
        int padding,
        double dpiScale,
        int origPixelWidth,
        int origPixelHeight)
    {
        double pxX = Math.Clamp((r.X1 - padding) / upscale, 0, origPixelWidth);
        double pxY = Math.Clamp((r.Y1 - padding) / upscale, 0, origPixelHeight);
        double pxW = Math.Clamp(r.Width / upscale, 1, origPixelWidth - pxX);
        double pxH = Math.Clamp(r.Height / upscale, 1, origPixelHeight - pxY);

        return new System.Windows.Rect(pxX / dpiScale, pxY / dpiScale, pxW / dpiScale, pxH / dpiScale);
    }

    private async Task<OcrResultData> RunWindowsOcrAsync(SKBitmap sourceBitmap, double dpiScale)
    {
        var blocks = new List<OcrBlockItem>();
        string usedLang = "Windows OCR";

        try
        {
            // Prefer Vietnamese if installed on Windows, else user profile language
            Windows.Media.Ocr.OcrEngine? engine = null;
            var installed = Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages;

            var viLang = installed.FirstOrDefault(l => l.LanguageTag.StartsWith("vi", StringComparison.OrdinalIgnoreCase));
            if (viLang != null)
            {
                engine = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(viLang);
            }
            engine ??= Windows.Media.Ocr.OcrEngine.TryCreateFromUserProfileLanguages();
            if (engine == null && installed.Count > 0)
            {
                engine = Windows.Media.Ocr.OcrEngine.TryCreateFromLanguage(installed[0]);
            }

            if (engine == null)
                return new OcrResultData { EngineUsed = "Windows OCR (Unavailable)" };

            usedLang = $"Windows OCR ({engine.RecognizerLanguage.LanguageTag})";

            using var bgra = sourceBitmap.Copy(SKColorType.Bgra8888);
            byte[] bytes = bgra.Bytes;
            using var softBmp = new SoftwareBitmap(BitmapPixelFormat.Bgra8, bgra.Width, bgra.Height, BitmapAlphaMode.Premultiplied);
            softBmp.CopyFromBuffer(bytes.AsBuffer());

            var result = await engine.RecognizeAsync(softBmp);
            foreach (var line in result.Lines)
            {
                if (string.IsNullOrWhiteSpace(line.Text) || line.Words.Count == 0)
                    continue;

                double minX = line.Words.Min(w => w.BoundingRect.Left) / dpiScale;
                double minY = line.Words.Min(w => w.BoundingRect.Top) / dpiScale;
                double maxX = line.Words.Max(w => w.BoundingRect.Right) / dpiScale;
                double maxY = line.Words.Max(w => w.BoundingRect.Bottom) / dpiScale;

                var block = new OcrBlockItem
                {
                    OriginalText = NormalizeText(line.Text),
                    Confidence = 0.92f,
                    Bounds = new System.Windows.Rect(minX, minY, Math.Max(4, maxX - minX), Math.Max(4, maxY - minY))
                };

                foreach (var w in line.Words)
                {
                    block.Words.Add(new OcrWordItem
                    {
                        Text = NormalizeText(w.Text),
                        Confidence = 0.92f,
                        Bounds = new System.Windows.Rect(
                            w.BoundingRect.Left / dpiScale,
                            w.BoundingRect.Top / dpiScale,
                            Math.Max(2, w.BoundingRect.Width / dpiScale),
                            Math.Max(2, w.BoundingRect.Height / dpiScale))
                    });
                }

                blocks.Add(block);
            }
        }
        catch
        {
            // Ignore WinRT OCR transient failures
        }

        return new OcrResultData
        {
            EngineUsed = usedLang,
            Blocks = blocks
        };
    }

    private OcrResultData RunRapidOcr(SKBitmap sourceBitmap, double dpiScale)
    {
        lock (_rapidLock)
        {
            if (_rapidOcr == null)
            {
                _rapidOcr = new RapidOcr();
                _rapidOcr.InitModels();
            }
        }

        var options = RapidOcrOptions.Default with { ReturnWordBox = true };
        var result = _rapidOcr.Detect(sourceBitmap, options);
        var blocks = new List<OcrBlockItem>();

        foreach (var tb in result.TextBlocks)
        {
            string text = NormalizeText(tb.Text);
            if (string.IsNullOrWhiteSpace(text) || tb.BoxPoints == null || tb.BoxPoints.Length == 0)
                continue;

            double minX = tb.BoxPoints.Min(p => p.X) / dpiScale;
            double minY = tb.BoxPoints.Min(p => p.Y) / dpiScale;
            double maxX = tb.BoxPoints.Max(p => p.X) / dpiScale;
            double maxY = tb.BoxPoints.Max(p => p.Y) / dpiScale;

            float score = tb.CharScores is { Length: > 0 } ? (float)tb.CharScores.Average() : 0.85f;
            var block = new OcrBlockItem
            {
                OriginalText = text,
                Confidence = score,
                Bounds = new System.Windows.Rect(minX, minY, Math.Max(4, maxX - minX), Math.Max(4, maxY - minY))
            };

            if (tb.WordResults != null)
            {
                foreach (var w in tb.WordResults)
                {
                    if (w.BoxPoints == null || w.BoxPoints.Length == 0) continue;
                    double wx0 = w.BoxPoints.Min(p => p.X) / dpiScale;
                    double wy0 = w.BoxPoints.Min(p => p.Y) / dpiScale;
                    double wx1 = w.BoxPoints.Max(p => p.X) / dpiScale;
                    double wy1 = w.BoxPoints.Max(p => p.Y) / dpiScale;
                    block.Words.Add(new OcrWordItem
                    {
                        Text = NormalizeText(w.Text),
                        Confidence = w.Score,
                        Bounds = new System.Windows.Rect(wx0, wy0, Math.Max(2, wx1 - wx0), Math.Max(2, wy1 - wy0))
                    });
                }
            }

            blocks.Add(block);
        }

        return new OcrResultData
        {
            EngineUsed = "RapidOCR (PP-OCRv5 ONNX)",
            Blocks = blocks
        };
    }

    public static string NormalizeText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Trim().Normalize(NormalizationForm.FormC);
    }

    public void Dispose()
    {
        _rapidOcr?.Dispose();
    }
}
