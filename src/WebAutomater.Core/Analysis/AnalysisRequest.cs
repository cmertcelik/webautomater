using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WebAutomater.Core.Analysis;

/// <summary>
/// Dil modeli API'sinin ayarları. Gövde ve adres birer şablondur: içindeki yer tutucular her grup için doldurulur.
/// <list type="bullet">
/// <item><c>{text}</c>: ana dokümanların okuma sırasıyla çıkarılmış metni</item>
/// <item><c>{group}</c>: grup klasörünün adı (34765-vesayet)</item>
/// <item><c>{number}</c>: dosya numarası (34765)</item>
/// <item><c>{files}</c>: metni gönderilen PDF'lerin adları</item>
/// </list>
/// </summary>
public sealed record AnalysisApiSettings
{
    public string Endpoint { get; init; } = "";

    public string Method { get; init; } = "POST";

    /// <summary>Her satıra bir başlık: <c>Ad: değer</c>. Boş satırlar ve # ile başlayanlar atlanır.</summary>
    public string Headers { get; init; } = "";

    public string Body { get; init; } = "";

    /// <summary>Yanıtta gösterilecek alan: "content" ya da "choices.0.message.content" gibi noktalı yol. Boşsa yanıtın tamamı.</summary>
    public string ResultField { get; init; } = "";

    /// <summary>Grup klasöründe metni gönderilecek PDF'lerin adında geçen kelimeler (virgülle ayrılır).</summary>
    public string MainDocumentKeywords { get; init; } = DefaultKeywords;

    public int TimeoutSeconds { get; init; } = 300;

    /// <summary>Metin bundan uzunsa kısaltılır (0: sınırsız).</summary>
    public int MaxTextChars { get; init; }

    /// <summary>Kurum içi sunucuların kendinden imzalı sertifikası kabul edilsin.</summary>
    public bool AllowInsecure { get; init; }

    public const string DefaultKeywords = "ana döküman, ana doküman";
}

/// <summary>Bir grubun API'ye gönderilecek bilgileri.</summary>
public sealed record AnalysisInput(string GroupName, string Number, IReadOnlyList<string> Files, string Text);

/// <summary>Ayarlardan ve grup bilgisinden HTTP isteği kurar.</summary>
public static partial class AnalysisRequestBuilder
{
    public static readonly string[] Methods = ["POST", "PUT", "PATCH", "GET"];

    [GeneratedRegex(@"\{\s*(text|group|number|files)\s*\}", RegexOptions.IgnoreCase)]
    private static partial Regex PlaceholderPattern();

    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    // HttpClient bunları kendisi yönetir.
    private static readonly HashSet<string> DroppedHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "content-length", "connection", "transfer-encoding", "accept-encoding",
    };

    /// <summary>Deneme ve doğrulama için kullanılan örnek grup.</summary>
    public static readonly AnalysisInput Sample = new("34765-ornek", "34765", ["34765 ana döküman.pdf"],
        "Bu bir deneme metnidir. \"Tırnak\", satır sonu\nve Türkçe karakterler (ğüşiöç) doğru gönderiliyor mu?");

    public static bool LooksLikeJson(string? body)
    {
        var trimmed = body?.TrimStart() ?? "";
        return trimmed.StartsWith('{') || trimmed.StartsWith('[');
    }

    public static bool HasTextPlaceholder(string? text) =>
        text is not null && PlaceholderPattern().Matches(text).Any(m => m.Groups[1].Value.Equals("text", StringComparison.OrdinalIgnoreCase));

    /// <summary>Başlık metnini çözer; anlaşılmayan satırlar <paramref name="errors"/>'a eklenir.</summary>
    public static List<KeyValuePair<string, string>> ParseHeaders(string? text, List<string>? errors = null)
    {
        var headers = new List<KeyValuePair<string, string>>();
        var lineNo = 0;
        foreach (var raw in (text ?? "").Split('\n'))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
                continue;
            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                errors?.Add($"Başlıklar {lineNo}. satır: \"Ad: değer\" biçiminde olmalı.");
                continue;
            }

            var name = line[..colon].Trim();
            if (name.Any(char.IsWhiteSpace))
            {
                errors?.Add($"Başlıklar {lineNo}. satır: başlık adında boşluk olamaz ({name}).");
                continue;
            }

            if (!DroppedHeaders.Contains(name))
                headers.Add(new(name, line[(colon + 1)..].Trim()));
        }

        return headers;
    }

    /// <summary>Ayarları denetler: hatalar (gönderilemez) ve uyarılar.</summary>
    public static (List<string> Errors, List<string> Warnings) Validate(AnalysisApiSettings settings)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var endpoint = settings.Endpoint.Trim();
        if (endpoint.Length == 0)
            errors.Add("API adresini (endpoint) yazın.");
        else if (!Uri.TryCreate(Substitute(endpoint, Sample, Uri.EscapeDataString), UriKind.Absolute, out var uri) ||
                 uri.Scheme is not ("http" or "https"))
            errors.Add($"API adresi geçersiz: {endpoint} (https://... ile başlamalı).");

        if (!Methods.Contains(settings.Method.Trim().ToUpperInvariant()))
            errors.Add($"Yöntem şunlardan biri olmalı: {string.Join(", ", Methods)}.");

        ParseHeaders(settings.Headers, errors);

        var hasBody = !string.IsNullOrWhiteSpace(settings.Body);
        if (hasBody && LooksLikeJson(settings.Body))
        {
            try
            {
                using var _ = JsonDocument.Parse(BuildBody(settings.Body, Sample));
            }
            catch (JsonException ex)
            {
                errors.Add($"Gövde geçerli JSON değil (yer tutucular doldurulduktan sonra): {ex.Message}. " +
                           "Metin yer tutucusunu tırnak içine yazın: \"content\": \"{text}\".");
            }
        }

        if (!HasTextPlaceholder(settings.Body) && !HasTextPlaceholder(settings.Endpoint))
            warnings.Add("Gövdede {text} yok: PDF metninin konacağı yeri {text} yazarak işaretleyin, yoksa metin gönderilmez.");
        if (settings.Method.Trim().Equals("GET", StringComparison.OrdinalIgnoreCase) && hasBody)
            warnings.Add("GET isteğinde gövde gönderilmez; çoğu API POST bekler.");
        if (settings.TimeoutSeconds is < 10 or > 3600)
            warnings.Add("Zaman aşımı 10–3600 saniye arasında olmalı; en yakın değer kullanılacak.");
        return (errors, warnings);
    }

    /// <summary>
    /// Gövde şablonunu doldurur. Gövde JSON ise değerler JSON metni içine güvenle konacak biçimde kaçırılır
    /// (tırnak, ters bölü, satır sonu); şablonda yer tutucu tırnak içinde yazılmalıdır: <c>"content": "{text}"</c>.
    /// </summary>
    public static string BuildBody(string template, AnalysisInput input)
    {
        if (!LooksLikeJson(template))
            return Substitute(template, input, v => v);
        return Substitute(template, input, v =>
        {
            var json = JsonSerializer.Serialize(v, Relaxed);
            return json[1..^1];
        });
    }

    public static HttpRequestMessage Build(AnalysisApiSettings settings, AnalysisInput input)
    {
        var method = settings.Method.Trim().ToUpperInvariant();
        var request = new HttpRequestMessage(new HttpMethod(method), Substitute(settings.Endpoint.Trim(), input, Uri.EscapeDataString));
        var json = LooksLikeJson(settings.Body);
        if (method != "GET" && !string.IsNullOrWhiteSpace(settings.Body))
        {
            request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(BuildBody(settings.Body, input)));
            request.Content.Headers.ContentType = new MediaTypeHeaderValue(json ? "application/json" : "text/plain") { CharSet = "utf-8" };
        }

        foreach (var (name, value) in ParseHeaders(settings.Headers))
        {
            if (request.Headers.TryAddWithoutValidation(name, value))
                continue;
            // İçerik başlıkları (Content-Type vb.) yalnızca gövdeye eklenebilir.
            if (request.Content is null)
                continue;
            request.Content.Headers.Remove(name);
            request.Content.Headers.TryAddWithoutValidation(name, value);
        }

        if (!request.Headers.Accept.Any())
            request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private static string Substitute(string text, AnalysisInput input, Func<string, string> encode) =>
        PlaceholderPattern().Replace(text, m => encode(m.Groups[1].Value.ToLowerInvariant() switch
        {
            "text" => input.Text,
            "group" => input.GroupName,
            "number" => input.Number,
            _ => string.Join(", ", input.Files.Select(Path.GetFileName)),
        }));

    /// <summary>Ayar penceresindeki "Örnek" düğmesi: Claude Messages API'si için hazır şablon.</summary>
    public static AnalysisApiSettings ClaudeExample(AnalysisApiSettings current) => current with
    {
        Endpoint = "https://api.anthropic.com/v1/messages",
        Method = "POST",
        Headers = "x-api-key: BURAYA-API-ANAHTARI\nanthropic-version: 2023-06-01",
        Body = """
               {
                 "model": "claude-opus-5-5",
                 "max_tokens": 16000,
                 "system": "Sana bir dava dosyasının ana dokümanının metni verilecek. Metni analiz et ve yalnızca JSON döndür; JSON dışında hiçbir şey yazma.",
                 "messages": [
                   {
                     "role": "user",
                     "content": "Dosya: {group}\n\nBelge metni:\n{text}\n\nŞu alanlarla JSON döndür: konu, taraflar, tarih, ozet."
                   }
                 ]
               }
               """,
        ResultField = "content",
    };
}
