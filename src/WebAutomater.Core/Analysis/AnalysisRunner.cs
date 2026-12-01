using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using WebAutomater.Core.Documents;
using WebAutomater.Core.Http;
using WebAutomater.Core.Text;

namespace WebAutomater.Core.Analysis;

/// <summary>Analiz edilecek bir grup klasörü ve içindeki ana doküman PDF'leri.</summary>
public sealed record AnalysisGroup(string Folder, string Name, string Number, IReadOnlyList<string> MainDocuments);

/// <summary>Bir grubun analiz sonucu; uygulama kapanınca da saklanır.</summary>
public sealed record AnalysisRecord(
    string Folder,
    string GroupName,
    DateTime AnalyzedAt,
    IReadOnlyList<string> Files,
    string Fingerprint,
    int? StatusCode,
    string StatusText,
    string Body,
    string? Content,
    string? Error,
    double ElapsedSeconds,
    IReadOnlyList<string> Warnings)
{
    public bool IsSuccess => Error is null && Content is not null;
}

/// <summary>Grup klasörlerini bulur, ana dokümanların metnini çıkarır, API'ye gönderir.</summary>
public static class AnalysisRunner
{
    private static readonly EnumerationOptions TopLevel = new()
    {
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.Hidden | FileAttributes.System,
        RecurseSubdirectories = false,
    };

    private static readonly IComparer<string> NameComparer = new NaturalStringComparer(CultureInfo.GetCultureInfo("tr-TR"));

    /// <summary>
    /// <paramref name="location"/> içindeki numara klasörleri (34765, 34765-vesayet). Klasörün kendisi bir numara klasörüyse
    /// ve içinde başka numara klasörü yoksa yalnızca o.
    /// </summary>
    public static List<AnalysisGroup> FindGroups(string location, GroupingOptions options, string keywords)
    {
        var words = GroupingTag.ParseKeywords(keywords).Select(Compact).Where(w => w.Length > 0).ToList();
        var groups = new List<AnalysisGroup>();
        foreach (var dir in Directory.EnumerateDirectories(location, "*", TopLevel).OrderBy(p => Path.GetFileName(p), NameComparer))
        {
            if (CaseFolderName.TryParse(Path.GetFileName(dir), options, out var name))
                groups.Add(new AnalysisGroup(dir, Path.GetFileName(dir), name.Number, MainDocuments(dir, words)));
        }

        if (groups.Count == 0 && IsCaseFolder(location, options, out var self))
            groups.Add(new AnalysisGroup(location, Path.GetFileName(Path.TrimEndingDirectorySeparator(location)), self.Number,
                MainDocuments(location, words)));
        return groups;
    }

    public static bool IsCaseFolder(string folder, GroupingOptions options, out CaseFolderName name) =>
        CaseFolderName.TryParse(Path.GetFileName(Path.TrimEndingDirectorySeparator(folder)), options, out name);

    /// <summary>Adında anahtar kelimelerden biri geçen PDF'ler. Büyük/küçük harf, Türkçe karakter, boşluk ve tire farkı gözetilmez.</summary>
    public static bool IsMainDocument(string fileName, string keywords) =>
        IsMainDocument(fileName, GroupingTag.ParseKeywords(keywords).Select(Compact).Where(w => w.Length > 0).ToList());

    private static bool IsMainDocument(string fileName, IReadOnlyList<string> words)
    {
        if (!fileName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            return false;
        var name = Compact(Path.GetFileNameWithoutExtension(fileName));
        return words.Any(name.Contains);
    }

    private static List<string> MainDocuments(string folder, IReadOnlyList<string> words) =>
        Directory.EnumerateFiles(folder, "*.pdf", TopLevel)
            .Where(f => IsMainDocument(Path.GetFileName(f), words))
            .OrderBy(p => Path.GetFileName(p), NameComparer)
            .ToList();

    // "Ana Döküman", "ana_dokuman", "ANA-DOKÜMAN" → "anadokuman".
    private static string Compact(string text) => new(TextFold.Fold(text).Where(char.IsLetterOrDigit).ToArray());

    /// <summary>Dosyalar değişmediyse aynı kalan iz: önceki başarılı analiz tekrar gönderilmez.</summary>
    public static string Fingerprint(IEnumerable<string> files)
    {
        var sb = new StringBuilder();
        foreach (var file in files)
        {
            var info = new FileInfo(file);
            sb.Append(info.Name).Append('|').Append(info.Exists ? info.Length : -1).Append('|')
                .Append(info.Exists ? info.LastWriteTimeUtc.Ticks : 0).Append(';');
        }

        return sb.ToString();
    }

    /// <summary>Ana dokümanların metni; birden çok dosya varsa her biri adıyla başlar.</summary>
    /// <returns>Metin ve okunamayan dosyalar için uyarılar.</returns>
    public static (string Text, List<string> Warnings) ExtractText(IReadOnlyList<string> files, int maxChars, CancellationToken token)
    {
        var warnings = new List<string>();
        var parts = new List<string>();
        foreach (var file in files)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                using var document = PdfDocument.Open(file);
                var text = document.GetReadingText(token);
                if (string.IsNullOrWhiteSpace(text))
                {
                    warnings.Add($"{Path.GetFileName(file)}: metin katmanı yok (taranmış görüntü olabilir).");
                    continue;
                }

                parts.Add(files.Count > 1 ? $"=== {Path.GetFileName(file)} ===\n{text}" : text);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                warnings.Add($"{Path.GetFileName(file)}: açılamadı ({ex.Message}).");
            }
        }

        var all = string.Join("\n\n\n", parts);
        if (maxChars > 0 && all.Length > maxChars)
        {
            warnings.Add($"Metin {all.Length:N0} karakter; ayardaki sınır nedeniyle ilk {maxChars:N0} karakteri gönderildi.");
            all = all[..maxChars];
        }

        return (all, warnings);
    }

    /// <summary>İsteği gönderir. 429 ve geçici sunucu hatalarında (502/503/504/529) iki kez daha dener.</summary>
    public static async Task<(int? Status, string StatusText, string Body, string? Error, TimeSpan Elapsed)> SendAsync(
        HttpClient client, AnalysisApiSettings settings, AnalysisInput input, CancellationToken token)
    {
        var watch = Stopwatch.StartNew();
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = AnalysisRequestBuilder.Build(settings, input);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, token);
                var body = await response.Content.ReadAsStringAsync(token);
                var status = (int)response.StatusCode;
                if (attempt < 3 && status is 429 or 502 or 503 or 504 or 529)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5 * attempt);
                    await Task.Delay(wait > TimeSpan.FromSeconds(60) ? TimeSpan.FromSeconds(60) : wait, token);
                    continue;
                }

                return (status, response.ReasonPhrase ?? response.StatusCode.ToString(), body,
                    response.IsSuccessStatusCode ? null : $"HTTP {status} {response.ReasonPhrase}" + (ServerMessage(body) is { } m ? $": {m}" : ""),
                    watch.Elapsed);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (TaskCanceledException)
            {
                return (null, "Hata", "", $"Zaman aşımı: sunucu {client.Timeout.TotalSeconds:0} saniyede yanıt vermedi.", watch.Elapsed);
            }
            catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or FormatException)
            {
                return (null, "Hata", "", Describe(ex), watch.Elapsed);
            }
        }
    }

    /// <summary>Bir grubu baştan sona analiz eder: metni çıkarır, gönderir, sonucu okur. Hata fırlatmaz (iptal hariç).</summary>
    public static async Task<AnalysisRecord> AnalyzeAsync(HttpClient client, AnalysisApiSettings settings, AnalysisGroup group,
        CancellationToken token)
    {
        var files = group.MainDocuments;
        var fingerprint = Fingerprint(files);
        AnalysisRecord Fail(string error, List<string> warnings) =>
            new(group.Folder, group.Name, DateTime.Now, files.Select(f => Path.GetFileName(f)).ToList(), fingerprint, null, "", "", null, error, 0, warnings);

        var (text, warnings) = await Task.Run(() => ExtractText(files, settings.MaxTextChars, token), token);
        if (text.Trim().Length == 0)
            return Fail("Ana dokümanlardan metin çıkarılamadı (taranmış görüntü olabilir); API'ye gönderilmedi.", warnings);

        var input = new AnalysisInput(group.Name, group.Number, files, text);
        var (status, statusText, body, error, elapsed) = await SendAsync(client, settings, input, token);
        string? content = null;
        if (error is null)
            (content, error) = AnalysisResponseReader.Extract(body, settings.ResultField);
        return new AnalysisRecord(group.Folder, group.Name, DateTime.Now, files.Select(f => Path.GetFileName(f)).ToList(), fingerprint,
            status, statusText, body, content, error, elapsed.TotalSeconds, warnings);
    }

    public static HttpClient CreateClient(AnalysisApiSettings settings)
    {
        var client = QuerySender.CreateClient(settings.AllowInsecure);
        client.Timeout = TimeSpan.FromSeconds(Math.Clamp(settings.TimeoutSeconds, 10, 3600));
        return client;
    }

    private static string? ServerMessage(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            // {"error":{"message":"..."}} (Claude, OpenAI) ya da {"message":"..."}
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("error", out var err))
                {
                    if (err.ValueKind == JsonValueKind.String)
                        return err.GetString();
                    if (err.ValueKind == JsonValueKind.Object && err.TryGetProperty("message", out var m) && m.ValueKind == JsonValueKind.String)
                        return m.GetString();
                }

                if (root.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.String)
                    return msg.GetString();
            }
        }
        catch (JsonException)
        {
        }

        var plain = body.Trim();
        return plain.Length == 0 ? null : plain.Length > 200 ? plain[..200] + "…" : plain;
    }

    private static string Describe(Exception ex)
    {
        var messages = new List<string>();
        for (var e = ex; e is not null; e = e.InnerException)
        {
            if (!messages.Contains(e.Message))
                messages.Add(e.Message);
        }

        return string.Join(" → ", messages);
    }
}

/// <summary>Grup klasörü → son analiz sonucu. Uygulama ayar klasöründe tek JSON dosyası olarak saklanır.</summary>
public sealed class AnalysisStore(string path)
{
    private static readonly StringComparer PathComparer =
        OperatingSystem.IsLinux() ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;

    private Dictionary<string, AnalysisRecord> _records = new(PathComparer);

    public string FilePath { get; } = path;

    public int Count => _records.Count;

    public static string Key(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    public AnalysisRecord? Get(string folder) => _records.GetValueOrDefault(Key(folder));

    public void Set(AnalysisRecord record) => _records[Key(record.Folder)] = record;

    /// <summary><paramref name="folder"/> ve altındaki klasörlerin kayıt sayısı.</summary>
    public int CountUnder(string folder) => KeysUnder(folder).Count;

    /// <summary><paramref name="folder"/> ve altındaki klasörlerin kayıtlarını siler (sıfırdan analiz için).</summary>
    public int RemoveUnder(string folder)
    {
        var keys = KeysUnder(folder);
        foreach (var key in keys)
            _records.Remove(key);
        return keys.Count;
    }

    private List<string> KeysUnder(string folder)
    {
        var root = Key(folder);
        var prefix = root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        return _records.Keys.Where(k => PathComparer.Equals(k, root) || k.StartsWith(prefix, comparison)).ToList();
    }

    /// <summary>Klasör ya da üst klasörü taşınınca/yeniden adlandırılınca kayıtlar yeni yola geçer.</summary>
    public bool Relocate(string oldPath, string newPath)
    {
        var oldKey = Key(oldPath);
        var prefix = oldKey + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
        var moved = _records.Where(r => PathComparer.Equals(r.Key, oldKey) || r.Key.StartsWith(prefix, comparison)).ToList();
        foreach (var (key, record) in moved)
        {
            _records.Remove(key);
            var folder = PathComparer.Equals(key, oldKey) ? Key(newPath) : Path.Combine(Key(newPath), key[prefix.Length..]);
            _records[folder] = record with { Folder = folder, GroupName = Path.GetFileName(folder) };
        }

        return moved.Count > 0;
    }

    public void Load()
    {
        try
        {
            var list = JsonSerializer.Deserialize<List<AnalysisRecord>>(File.ReadAllText(FilePath)) ?? [];
            _records = list.ToDictionary(r => Key(r.Folder), PathComparer);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_records.Values.ToList(), new JsonSerializerOptions { WriteIndented = true }));
        File.Move(temp, FilePath, overwrite: true);
    }
}
