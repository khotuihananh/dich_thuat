namespace LumiTrans.Models;

public sealed class LanguageOption
{
    public string Code { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string NativeName { get; set; } = string.Empty;

    public override string ToString() => Name;
}

public sealed class DictionaryEntry
{
    public string PartOfSpeech { get; set; } = string.Empty;
    public List<string> Terms { get; set; } = new();
}

public sealed class TranslationResult
{
    public bool Success { get; set; }
    public string SourceText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    public string DetectedSourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "vi";
    public string? Phonetic { get; set; }
    public List<DictionaryEntry> DictionaryEntries { get; set; } = new();
    public string ProviderName { get; set; } = string.Empty;
    public string? ErrorMessage { get; set; }
}

public sealed class TranslationHistoryItem
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime Timestamp { get; set; } = DateTime.Now;
    public string SourceLanguage { get; set; } = "auto";
    public string TargetLanguage { get; set; } = "vi";
    public string SourceText { get; set; } = string.Empty;
    public string TranslatedText { get; set; } = string.Empty;
    public string Mode { get; set; } = "Quick"; // Quick | Lens | Hub
}
