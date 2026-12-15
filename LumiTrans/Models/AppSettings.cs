using System.Text.Json.Serialization;

namespace LumiTrans.Models;

public enum OcrEngineType
{
    Auto,
    Tesseract,
    WindowsOcr,
    RapidOcr
}

public enum TranslationProviderType
{
    GoogleFree,
    GeminiApi,
    OpenAiCompatible
}

public enum QuickTriggerMode
{
    SmartBacktick,      // Press ` after selecting text (or when UIA detects selection)
    DoubleBacktick,     // Press `` quickly anywhere
    ModifierHotkey      // Standard modifier + key (e.g. Alt + `, Ctrl + Q)
}

public sealed class AppSettings
{
    public QuickTriggerMode QuickTriggerMode { get; set; } = QuickTriggerMode.SmartBacktick;

    /// <summary>Virtual-Key code for Quick Translate (default 0xC0 = VK_OEM_3 '`').</summary>
    public int QuickHotkeyVk { get; set; } = 0xC0;

    /// <summary>Modifier flags (0=None, 1=Alt, 2=Ctrl, 4=Shift, 8=Win) when using ModifierHotkey mode.</summary>
    public int QuickHotkeyModifiers { get; set; } = 0;

    /// <summary>Lens Snip hotkey VK (default 0x51 = 'Q', combined with Alt -> Alt+Q).</summary>
    public int LensHotkeyVk { get; set; } = 0x51;
    public int LensHotkeyModifiers { get; set; } = 1; // Alt

    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "vi";

    public OcrEngineType OcrEngine { get; set; } = OcrEngineType.Auto;

    /// <summary>Tesseract language codes joined by '+', e.g. "vie+eng" or "vie+eng+jpn".</summary>
    public string TesseractLanguages { get; set; } = "vie+eng";

    public TranslationProviderType TranslationProvider { get; set; } = TranslationProviderType.GoogleFree;
    public string ApiKey { get; set; } = string.Empty;
    public string ApiBaseUrl { get; set; } = "https://api.openai.com/v1";
    public string AiModel { get; set; } = "gemini-2.5-flash";

    public bool AutoCopyTranslation { get; set; } = false;
    public bool AutoReverseViEn { get; set; } = true;
    public bool RestoreClipboardAfterCapture { get; set; } = true;
    public bool StartWithWindows { get; set; } = false;
    public bool DarkTheme { get; set; } = true;

    public double DefaultLensOverlayOpacity { get; set; } = 0.94;
    public double QuickPopupWidth { get; set; } = 640;
    public double QuickPopupHeight { get; set; } = 260;
    public string PreferredOverlayFont { get; set; } = "Segoe UI Variable Text";

    /// <summary>Process names (without .exe) where single-key ` is ignored unless UIA reports an active selection.</summary>
    public List<string> ExcludedBacktickProcesses { get; set; } = new()
    {
        "windowsterminal", "cmd", "powershell", "pwsh", "code", "devenv", "rider64", "idea64", "notepad++"
    };

    [JsonIgnore]
    public string QuickHotkeyDisplay => FormatHotkey(QuickTriggerMode == QuickTriggerMode.ModifierHotkey ? QuickHotkeyModifiers : 0, QuickHotkeyVk, QuickTriggerMode);

    [JsonIgnore]
    public string LensHotkeyDisplay => FormatHotkey(LensHotkeyModifiers, LensHotkeyVk, QuickTriggerMode.ModifierHotkey);

    public static string FormatHotkey(int modifiers, int vk, QuickTriggerMode mode)
    {
        if (mode == QuickTriggerMode.DoubleBacktick && vk == 0xC0)
            return "Nhấn đúp ` `";

        var parts = new List<string>();
        if ((modifiers & 2) != 0) parts.Add("Ctrl");
        if ((modifiers & 1) != 0) parts.Add("Alt");
        if ((modifiers & 4) != 0) parts.Add("Shift");
        if ((modifiers & 8) != 0) parts.Add("Win");

        string keyName = vk switch
        {
            0xC0 => "`",
            0xBD => "-",
            0xBB => "=",
            0xDB => "[",
            0xDD => "]",
            0xDC => "\\",
            0xBA => ";",
            0xDE => "'",
            0xBC => ",",
            0xBE => ".",
            0xBF => "/",
            0x20 => "Space",
            0x09 => "Tab",
            0x2D => "Insert",
            0x2E => "Delete",
            0x24 => "Home",
            0x23 => "End",
            0x21 => "PgUp",
            0x22 => "PgDn",
            0x13 => "Pause",
            >= 0x41 and <= 0x5A => ((char)vk).ToString(),
            >= 0x30 and <= 0x39 => ((char)vk).ToString(),
            >= 0x60 and <= 0x69 => $"Num{vk - 0x60}",
            >= 0x70 and <= 0x7B => $"F{vk - 0x6F}",
            _ => $"Key(0x{vk:X2})"
        };
        parts.Add(keyName);
        return string.Join(" + ", parts);
    }
}
