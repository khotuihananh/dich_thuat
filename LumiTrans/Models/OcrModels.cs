using System.Windows;
using System.Windows.Media;

namespace LumiTrans.Models;

public sealed class OcrWordItem
{
    public string Text { get; set; } = string.Empty;
    /// <summary>Bounding rectangle in DIPs relative to the captured region.</summary>
    public Rect Bounds { get; set; }
    public float Confidence { get; set; }
}

public sealed class OcrBlockItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string OriginalText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    /// <summary>Bounding rectangle in DIPs relative to the captured region.</summary>
    public Rect Bounds { get; set; }
    public float Confidence { get; set; }
    public System.Windows.Media.Color SampledBackgroundColor { get; set; } = System.Windows.Media.Color.FromRgb(28, 28, 32);
    public System.Windows.Media.Color ContrastForegroundColor { get; set; } = Colors.White;
    public double SuggestedFontSize { get; set; } = 13;
    public List<OcrWordItem> Words { get; set; } = new();
}

public sealed class OcrResultData
{
    public string EngineUsed { get; set; } = string.Empty;
    public string FullOriginalText { get; set; } = string.Empty;
    public string FullTranslatedText { get; set; } = string.Empty;
    public string DetectedLanguage { get; set; } = "auto";
    public List<OcrBlockItem> Blocks { get; set; } = new();
}

public sealed class TessLanguageInfo
{
    public string Code { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public bool IsInstalled { get; set; }
    public bool IsSelected { get; set; }
}
