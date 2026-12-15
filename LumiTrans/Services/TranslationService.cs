using System.Collections.Concurrent;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using LumiTrans.Models;
using Windows.Media.Core;
using Windows.Media.Playback;

namespace LumiTrans.Services;

public sealed class TranslationService
{
    public static readonly List<LanguageOption> SupportedTargetLanguages = new()
    {
        new() { Code = "vi", Name = "Tiếng Việt", NativeName = "Tiếng Việt" },
        new() { Code = "en", Name = "Tiếng Anh", NativeName = "English" },
        new() { Code = "ja", Name = "Tiếng Nhật", NativeName = "日本語" },
        new() { Code = "zh-CN", Name = "Tiếng Trung (Giản thể)", NativeName = "简体中文" },
        new() { Code = "zh-TW", Name = "Tiếng Trung (Phồn thể)", NativeName = "繁體中文" },
        new() { Code = "ko", Name = "Tiếng Hàn", NativeName = "한국어" },
        new() { Code = "fr", Name = "Tiếng Pháp", NativeName = "Français" },
        new() { Code = "de", Name = "Tiếng Đức", NativeName = "Deutsch" },
        new() { Code = "es", Name = "Tiếng Tây Ban Nha", NativeName = "Español" },
        new() { Code = "ru", Name = "Tiếng Nga", NativeName = "Русский" },
        new() { Code = "th", Name = "Tiếng Thái", NativeName = "ไทย" }
    };

    public static readonly List<LanguageOption> SupportedSourceLanguages = new()
    {
        new() { Code = "auto", Name = "Tự động phát hiện", NativeName = "Auto" },
        new() { Code = "en", Name = "Tiếng Anh", NativeName = "English" },
        new() { Code = "vi", Name = "Tiếng Việt", NativeName = "Tiếng Việt" },
        new() { Code = "ja", Name = "Tiếng Nhật", NativeName = "日本語" },
        new() { Code = "zh-CN", Name = "Tiếng Trung (Giản thể)", NativeName = "简体中文" },
        new() { Code = "ko", Name = "Tiếng Hàn", NativeName = "한국어" },
        new() { Code = "fr", Name = "Tiếng Pháp", NativeName = "Français" },
        new() { Code = "de", Name = "Tiếng Đức", NativeName = "Deutsch" },
        new() { Code = "es", Name = "Tiếng Tây Ban Nha", NativeName = "Español" },
        new() { Code = "ru", Name = "Tiếng Nga", NativeName = "Русский" },
        new() { Code = "th", Name = "Tiếng Thái", NativeName = "ไทย" }
    };

    private readonly SettingsService _settingsService;
    private readonly HttpClient _http;
    private readonly ConcurrentDictionary<string, TranslationResult> _cache = new();
    private MediaPlayer? _mediaPlayer;

    public TranslationService(SettingsService settingsService)
    {
        _settingsService = settingsService;
        _http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36");
    }

    public async Task<TranslationResult> TranslateAsync(
        string text,
        string? sourceLang = null,
        string? targetLang = null,
        CancellationToken ct = default,
        bool allowAutoReverse = false)
    {
        string normalized = text.Trim().Normalize(NormalizationForm.FormC);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return new TranslationResult { Success = false, ErrorMessage = "Không có văn bản để dịch." };
        }

        string sl = string.IsNullOrWhiteSpace(sourceLang) ? _settingsService.Current.SourceLanguage : sourceLang;
        string tl = string.IsNullOrWhiteSpace(targetLang) ? _settingsService.Current.TargetLanguage : targetLang;

        // Fast local heuristic for auto-reverse VI <-> EN
        if (allowAutoReverse && _settingsService.Current.AutoReverseViEn && sl == "auto")
        {
            if (tl == "vi" && ContainsVietnameseDiacritics(normalized))
            {
                tl = "en";
                sl = "vi";
            }
        }

        TranslationResult result = await ExecuteWithFallbackAsync(normalized, sl, tl, ct);

        // Second-pass auto-reverse based on server-detected language (e.g. unaccented Vietnamese or EN->VI)
        if (result.Success && allowAutoReverse && _settingsService.Current.AutoReverseViEn &&
            string.Equals(sourceLang ?? _settingsService.Current.SourceLanguage, "auto", StringComparison.OrdinalIgnoreCase))
        {
            string detected = result.DetectedSourceLanguage;
            if (tl == "vi" && detected.StartsWith("vi", StringComparison.OrdinalIgnoreCase))
            {
                result = await ExecuteWithFallbackAsync(normalized, "vi", "en", ct);
            }
            else if (tl == "en" && detected.StartsWith("en", StringComparison.OrdinalIgnoreCase))
            {
                result = await ExecuteWithFallbackAsync(normalized, "en", "vi", ct);
            }
        }

        return result;
    }

    private async Task<TranslationResult> ExecuteWithFallbackAsync(string normalized, string sl, string tl, CancellationToken ct)
    {
        string cacheKey = $"{_settingsService.Current.TranslationProvider}|{sl}|{tl}|{normalized}";
        if (_cache.TryGetValue(cacheKey, out var cached))
            return cached;

        TranslationResult result = _settingsService.Current.TranslationProvider switch
        {
            TranslationProviderType.GeminiApi when !string.IsNullOrWhiteSpace(_settingsService.Current.ApiKey)
                => await TranslateWithGeminiAsync(normalized, sl, tl, ct),
            TranslationProviderType.OpenAiCompatible when !string.IsNullOrWhiteSpace(_settingsService.Current.ApiKey)
                => await TranslateWithOpenAiAsync(normalized, sl, tl, ct),
            _ => await TranslateWithGoogleAndFallbacksAsync(normalized, sl, tl, ct)
        };

        if (result.Success)
        {
            result.TranslatedText = result.TranslatedText.Normalize(NormalizationForm.FormC);
            if (_cache.Count > 400) _cache.Clear();
            _cache[cacheKey] = result;
        }

        return result;
    }

    private async Task<TranslationResult> TranslateWithGoogleAndFallbacksAsync(string text, string sl, string tl, CancellationToken ct)
    {
        // Tier 1: Google Translate primary (gtx)
        var gtx = await TranslateWithGoogleFreeAsync(text, sl, tl, ct);
        if (gtx.Success) return gtx;

        // Tier 2: Google dict-chrome-ex endpoint (separate rate-limit bucket)
        var chromeEx = await TranslateWithGoogleChromeExAsync(text, sl, tl, ct);
        if (chromeEx.Success) return chromeEx;

        // Tier 3: MyMemory free independent API
        var myMemory = await TranslateWithMyMemoryAsync(text, sl, tl, ct);
        if (myMemory.Success) return myMemory;

        // Tier 4: AI API if user has configured an API key
        if (!string.IsNullOrWhiteSpace(_settingsService.Current.ApiKey))
        {
            var gemini = await TranslateWithGeminiAsync(text, sl, tl, ct);
            if (gemini.Success) return gemini;
        }

        return gtx;
    }

    public async Task TranslateBlocksAsync(
        List<OcrBlockItem> blocks,
        string? sourceLang = null,
        string? targetLang = null,
        CancellationToken ct = default)
    {
        if (blocks.Count == 0) return;

        // Batch all blocks into fewer requests when total length is modest to avoid 429 rate-limits
        if (blocks.Count > 1 && blocks.Sum(b => b.OriginalText.Length) <= 1800)
        {
            const string marker = "\n";
            string combined = string.Join(marker, blocks.Select(b => b.OriginalText.Replace("\n", " ").Trim()));
            var batchRes = await TranslateAsync(combined, sourceLang, targetLang, ct);
            if (batchRes.Success)
            {
                var lines = batchRes.TranslatedText.Split('\n');
                if (lines.Length == blocks.Count)
                {
                    for (int i = 0; i < blocks.Count; i++)
                        blocks[i].TranslatedText = lines[i].Trim();
                    return;
                }
            }
        }

        // Fallback: per-block translation with bounded concurrency
        using var semaphore = new SemaphoreSlim(4);
        var tasks = blocks.Select(async block =>
        {
            await semaphore.WaitAsync(ct);
            try
            {
                var res = await TranslateAsync(block.OriginalText, sourceLang, targetLang, ct);
                block.TranslatedText = res.Success ? res.TranslatedText : block.OriginalText;
            }
            catch
            {
                block.TranslatedText = block.OriginalText;
            }
            finally
            {
                semaphore.Release();
            }
        });

        await Task.WhenAll(tasks);
    }

    private static bool ContainsVietnameseDiacritics(string text)
    {
        foreach (char c in text)
        {
            if (c is 'ă' or 'â' or 'đ' or 'ê' or 'ô' or 'ơ' or 'ư' or
                'Ă' or 'Â' or 'Đ' or 'Ê' or 'Ô' or 'Ơ' or 'Ư' or
                (>= '\u1EA0' and <= '\u1EF9'))
            {
                return true;
            }
        }
        return false;
    }

    private static string GuessSourceLangForFallback(string text, string sl, string tl)
    {
        if (!string.IsNullOrWhiteSpace(sl) && sl != "auto") return sl;
        if (ContainsVietnameseDiacritics(text)) return "vi";

        foreach (char c in text)
        {
            if (c is >= '\u3040' and <= '\u30FF') return "ja";
            if (c is >= '\u4E00' and <= '\u9FFF') return "zh-CN";
            if (c is >= '\uAC00' and <= '\uD7AF') return "ko";
            if (c is >= '\u0400' and <= '\u04FF') return "ru";
            if (c is >= '\u0E00' and <= '\u0E7F') return "th";
        }
        return tl == "en" ? "vi" : "en";
    }

    private async Task<TranslationResult> TranslateWithGoogleFreeAsync(string text, string sl, string tl, CancellationToken ct)
    {
        try
        {
            string url = $"https://translate.googleapis.com/translate_a/single?client=gtx&sl={Uri.EscapeDataString(sl)}&tl={Uri.EscapeDataString(tl)}&dt=t&dt=bd&dt=rm&q={Uri.EscapeDataString(text)}";
            string json = await _http.GetStringAsync(url, ct);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var sb = new StringBuilder();
            string? phonetic = null;

            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0 && root[0].ValueKind == JsonValueKind.Array)
            {
                foreach (var segment in root[0].EnumerateArray())
                {
                    if (segment.ValueKind != JsonValueKind.Array || segment.GetArrayLength() == 0)
                        continue;

                    if (segment[0].ValueKind == JsonValueKind.String)
                        sb.Append(segment[0].GetString());

                    // Phonetic / transliteration often appears at index 3 of the last tuple
                    if (segment.GetArrayLength() > 3 && segment[3].ValueKind == JsonValueKind.String && string.IsNullOrEmpty(phonetic))
                        phonetic = segment[3].GetString();
                }
            }

            string detected = sl;
            if (root.GetArrayLength() > 2 && root[2].ValueKind == JsonValueKind.String)
            {
                detected = root[2].GetString() ?? sl;
            }

            var dictEntries = new List<DictionaryEntry>();
            if (root.GetArrayLength() > 1 && root[1].ValueKind == JsonValueKind.Array)
            {
                foreach (var entry in root[1].EnumerateArray())
                {
                    if (entry.ValueKind != JsonValueKind.Array || entry.GetArrayLength() < 2)
                        continue;

                    string pos = entry[0].ValueKind == JsonValueKind.String ? entry[0].GetString() ?? "" : "";
                    var terms = new List<string>();
                    if (entry[1].ValueKind == JsonValueKind.Array)
                    {
                        foreach (var term in entry[1].EnumerateArray())
                        {
                            if (term.ValueKind == JsonValueKind.String)
                                terms.Add(term.GetString()!.Normalize(NormalizationForm.FormC));
                        }
                    }
                    if (terms.Count > 0)
                        dictEntries.Add(new DictionaryEntry { PartOfSpeech = pos, Terms = terms.Take(5).ToList() });
                }
            }

            return new TranslationResult
            {
                Success = true,
                SourceText = text,
                TranslatedText = sb.ToString().Trim(),
                DetectedSourceLanguage = detected,
                TargetLanguage = tl,
                Phonetic = phonetic,
                DictionaryEntries = dictEntries,
                ProviderName = "Google Translate"
            };
        }
        catch (Exception ex)
        {
            return new TranslationResult
            {
                Success = false,
                SourceText = text,
                ErrorMessage = $"Lỗi dịch Google: {ex.Message}"
            };
        }
    }

    private async Task<TranslationResult> TranslateWithGoogleChromeExAsync(string text, string sl, string tl, CancellationToken ct)
    {
        try
        {
            string url = $"https://clients5.google.com/translate_a/t?client=dict-chrome-ex&sl={Uri.EscapeDataString(sl)}&tl={Uri.EscapeDataString(tl)}&q={Uri.EscapeDataString(text)}";
            string json = await _http.GetStringAsync(url, ct);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            string translated = string.Empty;
            string detected = sl;

            if (root.ValueKind == JsonValueKind.Array && root.GetArrayLength() > 0)
            {
                var first = root[0];
                if (first.ValueKind == JsonValueKind.Array && first.GetArrayLength() > 0)
                {
                    translated = first[0].GetString() ?? string.Empty;
                    if (first.GetArrayLength() > 1 && first[1].ValueKind == JsonValueKind.String)
                        detected = first[1].GetString() ?? sl;
                }
                else if (first.ValueKind == JsonValueKind.String)
                {
                    translated = first.GetString() ?? string.Empty;
                }
            }

            if (string.IsNullOrWhiteSpace(translated))
                return new TranslationResult { Success = false, SourceText = text };

            return new TranslationResult
            {
                Success = true,
                SourceText = text,
                TranslatedText = translated.Trim(),
                DetectedSourceLanguage = detected,
                TargetLanguage = tl,
                ProviderName = "Google (Backup)"
            };
        }
        catch (Exception ex)
        {
            return new TranslationResult { Success = false, SourceText = text, ErrorMessage = ex.Message };
        }
    }

    private async Task<TranslationResult> TranslateWithMyMemoryAsync(string text, string sl, string tl, CancellationToken ct)
    {
        try
        {
            string effectiveSl = GuessSourceLangForFallback(text, sl, tl);
            string url = $"https://api.mymemory.translated.net/get?q={Uri.EscapeDataString(text)}&langpair={Uri.EscapeDataString(effectiveSl)}|{Uri.EscapeDataString(tl)}";
            string json = await _http.GetStringAsync(url, ct);

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("responseStatus", out var statusProp) && statusProp.GetInt32() != 200)
                return new TranslationResult { Success = false, SourceText = text };

            string translated = root.GetProperty("responseData").GetProperty("translatedText").GetString() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(translated))
                return new TranslationResult { Success = false, SourceText = text };

            return new TranslationResult
            {
                Success = true,
                SourceText = text,
                TranslatedText = translated.Trim(),
                DetectedSourceLanguage = effectiveSl,
                TargetLanguage = tl,
                ProviderName = "MyMemory (Dự phòng)"
            };
        }
        catch (Exception ex)
        {
            return new TranslationResult { Success = false, SourceText = text, ErrorMessage = ex.Message };
        }
    }

    private async Task<TranslationResult> TranslateWithGeminiAsync(string text, string sl, string tl, CancellationToken ct)
    {
        try
        {
            var settings = _settingsService.Current;
            string model = string.IsNullOrWhiteSpace(settings.AiModel) ? "gemini-2.5-flash" : settings.AiModel;
            string url = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={Uri.EscapeDataString(settings.ApiKey)}";

            string prompt = $"Translate the following text from '{sl}' to '{tl}'. Return ONLY the natural, accurate translation without quotes or commentary:\n\n{text}";
            var payload = new
            {
                contents = new[]
                {
                    new { parts = new[] { new { text = prompt } } }
                }
            };

            using var content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");
            using var resp = await _http.PostAsync(url, content, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            resp.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(body);
            string translated = doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content")
                .GetProperty("parts")[0]
                .GetProperty("text")
                .GetString() ?? "";

            return new TranslationResult
            {
                Success = true,
                SourceText = text,
                TranslatedText = translated.Trim(),
                DetectedSourceLanguage = sl,
                TargetLanguage = tl,
                ProviderName = $"Gemini ({model})"
            };
        }
        catch (Exception ex)
        {
            // Graceful fallback to Google Free
            var fallback = await TranslateWithGoogleFreeAsync(text, sl, tl, ct);
            if (fallback.Success) return fallback;

            return new TranslationResult
            {
                Success = false,
                SourceText = text,
                ErrorMessage = $"Lỗi Gemini: {ex.Message}"
            };
        }
    }

    private async Task<TranslationResult> TranslateWithOpenAiAsync(string text, string sl, string tl, CancellationToken ct)
    {
        try
        {
            var settings = _settingsService.Current;
            string baseUrl = settings.ApiBaseUrl.TrimEnd('/');
            string model = string.IsNullOrWhiteSpace(settings.AiModel) ? "gpt-4o-mini" : settings.AiModel;
            string url = $"{baseUrl}/chat/completions";

            var payload = new
            {
                model,
                messages = new object[]
                {
                    new { role = "system", content = $"You are a precise translator. Translate from {sl} to {tl}. Output only the translated text." },
                    new { role = "user", content = text }
                },
                temperature = 0.2
            };

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
            req.Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

            using var resp = await _http.SendAsync(req, ct);
            string body = await resp.Content.ReadAsStringAsync(ct);
            resp.EnsureSuccessStatusCode();

            using var doc = JsonDocument.Parse(body);
            string translated = doc.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString() ?? "";

            return new TranslationResult
            {
                Success = true,
                SourceText = text,
                TranslatedText = translated.Trim(),
                DetectedSourceLanguage = sl,
                TargetLanguage = tl,
                ProviderName = $"AI ({model})"
            };
        }
        catch (Exception ex)
        {
            var fallback = await TranslateWithGoogleFreeAsync(text, sl, tl, ct);
            if (fallback.Success) return fallback;

            return new TranslationResult
            {
                Success = false,
                SourceText = text,
                ErrorMessage = $"Lỗi AI API: {ex.Message}"
            };
        }
    }

    public async Task SpeakAsync(string text, string langCode)
    {
        if (string.IsNullOrWhiteSpace(text)) return;

        try
        {
            string shortText = text.Length > 180 ? text[..180] : text;
            string tl = string.IsNullOrWhiteSpace(langCode) || langCode == "auto" ? "en" : langCode;
            string url = $"https://translate.googleapis.com/translate_tts?ie=UTF-8&client=tw-ob&tl={Uri.EscapeDataString(tl)}&q={Uri.EscapeDataString(shortText)}";

            byte[] audio = await _http.GetByteArrayAsync(url);
            string tempFile = Path.Combine(Path.GetTempPath(), $"lumitrans_tts_{Guid.NewGuid():N}.mp3");
            await File.WriteAllBytesAsync(tempFile, audio);

            // Play via WinRT MediaPlayer on background Media Foundation threads (never blocks UI/mouse)
            _mediaPlayer?.Pause();
            _mediaPlayer?.Dispose();
            _mediaPlayer = new MediaPlayer
            {
                Source = MediaSource.CreateFromUri(new Uri(tempFile))
            };
            _mediaPlayer.MediaEnded += (_, _) =>
            {
                try { File.Delete(tempFile); } catch { }
            };
            _mediaPlayer.Play();
        }
        catch { /* ignore TTS errors offline */ }
    }
}
