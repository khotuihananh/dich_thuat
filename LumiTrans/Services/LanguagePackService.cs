using System.IO;
using System.Net.Http;
using LumiTrans.Models;

namespace LumiTrans.Services;

public sealed class LanguagePackService
{
    private static readonly (string Code, string Name)[] Catalog =
    {
        ("vie", "Tiếng Việt (Vietnamese)"),
        ("eng", "Tiếng Anh (English)"),
        ("jpn", "Tiếng Nhật (Japanese)"),
        ("chi_sim", "Tiếng Trung Giản thể (Chinese Simplified)"),
        ("chi_tra", "Tiếng Trung Phồn thể (Chinese Traditional)"),
        ("kor", "Tiếng Hàn (Korean)"),
        ("fra", "Tiếng Pháp (French)"),
        ("deu", "Tiếng Đức (German)"),
        ("spa", "Tiếng Tây Ban Nha (Spanish)"),
        ("rus", "Tiếng Nga (Russian)"),
        ("tha", "Tiếng Thái (Thai)"),
        ("ita", "Tiếng Ý (Italian)"),
        ("por", "Tiếng Bồ Đào Nha (Portuguese)"),
        ("ind", "Tiếng Indonesia (Indonesian)"),
        ("ara", "Tiếng Ả Rập (Arabic)")
    };

    private readonly SettingsService _settingsService;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(60) };

    public LanguagePackService(SettingsService settingsService)
    {
        _settingsService = settingsService;
        EnsureBundledTessdataCopied();
    }

    public string TessdataDir => _settingsService.TessdataUserDir;

    public void EnsureBundledTessdataCopied()
    {
        string bundledDir = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "tessdata");
        if (!Directory.Exists(bundledDir)) return;

        foreach (string srcFile in Directory.GetFiles(bundledDir, "*.traineddata"))
        {
            string dstFile = Path.Combine(TessdataDir, Path.GetFileName(srcFile));
            if (!File.Exists(dstFile))
            {
                try { File.Copy(srcFile, dstFile, overwrite: false); } catch { }
            }
        }
    }

    public bool IsInstalled(string langCode) =>
        File.Exists(Path.Combine(TessdataDir, $"{langCode}.traineddata"));

    public List<string> GetAllInstalledCodes() =>
        Directory.GetFiles(TessdataDir, "*.traineddata")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(x => !string.IsNullOrEmpty(x))
            .Cast<string>()
            .ToList();

    public List<TessLanguageInfo> GetCatalogStatus()
    {
        var selected = _settingsService.Current.TesseractLanguages
            .Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return Catalog.Select(item => new TessLanguageInfo
        {
            Code = item.Code,
            DisplayName = item.Name,
            IsInstalled = File.Exists(Path.Combine(TessdataDir, $"{item.Code}.traineddata")),
            IsSelected = selected.Contains(item.Code)
        }).ToList();
    }

    public string GetAvailableTesseractLangString(string requested)
    {
        var parts = requested.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var installed = parts
            .Where(code => File.Exists(Path.Combine(TessdataDir, $"{code}.traineddata")))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (installed.Count > 0)
            return string.Join('+', installed);

        // Fallback to whatever is available in tessdata
        var anyInstalled = Directory.GetFiles(TessdataDir, "*.traineddata")
            .Select(Path.GetFileNameWithoutExtension)
            .Where(x => !string.IsNullOrEmpty(x))
            .Cast<string>()
            .ToList();

        return anyInstalled.Count > 0 ? string.Join('+', anyInstalled.Take(3)) : "eng";
    }

    public async Task DownloadTessdataAsync(string langCode, IProgress<double>? progress = null, CancellationToken ct = default)
    {
        string url = $"https://github.com/tesseract-ocr/tessdata_fast/raw/main/{langCode}.traineddata";
        string targetPath = Path.Combine(TessdataDir, $"{langCode}.traineddata");
        string tempPath = targetPath + ".tmp";

        using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
        response.EnsureSuccessStatusCode();

        long? totalBytes = response.Content.Headers.ContentLength;
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        await using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] buffer = new byte[65536];
            long readSoFar = 0;
            int read;
            while ((read = await stream.ReadAsync(buffer, ct)) > 0)
            {
                await fs.WriteAsync(buffer.AsMemory(0, read), ct);
                readSoFar += read;
                if (totalBytes.HasValue && totalBytes.Value > 0)
                {
                    progress?.Report((double)readSoFar / totalBytes.Value * 100.0);
                }
            }
        }

        if (File.Exists(targetPath)) File.Delete(targetPath);
        File.Move(tempPath, targetPath);
        progress?.Report(100.0);
    }

    public static List<(string Tag, string DisplayName)> GetInstalledWindowsOcrLanguages()
    {
        try
        {
            return Windows.Media.Ocr.OcrEngine.AvailableRecognizerLanguages
                .Select(l => (l.LanguageTag, l.DisplayName))
                .ToList();
        }
        catch
        {
            return new List<(string, string)>();
        }
    }
}
