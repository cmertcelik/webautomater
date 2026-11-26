using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace WebAutomater.Core.Analysis;

/// <summary>Analiz panelinde bir satır: başlık (iç içe alanın adı) ya da ad–değer çifti.</summary>
/// <param name="Key">Alan adı; düz metinde null.</param>
public sealed record AnalysisLine(int Depth, string? Key, string Value, bool IsHeader = false);

/// <summary>API yanıtından gösterilecek içeriği çıkarır ve okunaklı satırlara çevirir.</summary>
public static partial class AnalysisResponseReader
{
    private static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    [GeneratedRegex(@"^\s*```[a-zA-Z]*\s*\n(?<body>[\s\S]*?)\n\s*```\s*$")]
    private static partial Regex Fence();

    /// <summary>
    /// Yanıttan <paramref name="field"/> alanını çıkarır. Alan "content" gibi bir ad ya da "choices.0.message.content"
    /// gibi noktalı yol olabilir (sayılar dizi sırası). Yol bulunamazsa yanıttaki aynı adlı ilk alana bakılır.
    /// Alan <c>{"type":"text","text":...}</c> bloklarından oluşan bir diziyse (Claude) metin blokları birleştirilir.
    /// </summary>
    /// <returns>İçerik ya da hata mesajı.</returns>
    public static (string? Content, string? Error) Extract(string body, string? field)
    {
        if (string.IsNullOrWhiteSpace(field))
            return body.Trim().Length == 0 ? (null, "Yanıt boş.") : (body, null);

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return (null, "Yanıt JSON değil; sonuç alanı okunamadı. Ham yanıta bakın.");
        }

        using (doc)
        {
            if (Find(doc.RootElement, field.Trim()) is not { } value)
                return (null, $"Yanıtta \"{field.Trim()}\" alanı yok. Ham yanıta bakıp ayarlardaki sonuç alanını düzeltin.");
            var text = ToText(value);
            return text.Trim().Length == 0 ? (null, $"\"{field.Trim()}\" alanı boş geldi.") : (text, null);
        }
    }

    internal static JsonElement? Find(JsonElement root, string path)
    {
        var parts = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var current = root;
        var ok = true;
        foreach (var part in parts)
        {
            if (current.ValueKind == JsonValueKind.Array && int.TryParse(part, out var index))
            {
                if (index < 0 || index >= current.GetArrayLength())
                {
                    ok = false;
                    break;
                }

                current = current[index];
            }
            else if (current.ValueKind == JsonValueKind.Object && Property(current, part) is { } next)
            {
                current = next;
            }
            else
            {
                ok = false;
                break;
            }
        }

        if (ok)
            return current;
        var last = parts.LastOrDefault(p => !int.TryParse(p, out _));
        return last is null ? null : Search(root, last);
    }

    private static JsonElement? Property(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                return p.Value;
        }

        return null;
    }

    private static JsonElement? Search(JsonElement element, string name)
    {
        // Genişlik öncelikli: üstteki alan içteki aynı adlı alandan önce gelir.
        var queue = new Queue<JsonElement>([element]);
        while (queue.Count > 0)
        {
            var e = queue.Dequeue();
            if (e.ValueKind == JsonValueKind.Object)
            {
                if (Property(e, name) is { } found)
                    return found;
                foreach (var p in e.EnumerateObject())
                    queue.Enqueue(p.Value);
            }
            else if (e.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in e.EnumerateArray())
                    queue.Enqueue(item);
            }
        }

        return null;
    }

    private static string ToText(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.String)
            return value.GetString() ?? "";
        if (value.ValueKind == JsonValueKind.Array && value.GetArrayLength() > 0 &&
            value.EnumerateArray().Any(IsTextBlock))
            // Claude yanıtında "content" düşünme, araç ve metin bloklarından oluşabilir: yalnızca metin blokları.
            return string.Join("\n\n", value.EnumerateArray().Where(IsTextBlock).Select(b => Property(b, "text")!.Value.GetString()));
        return JsonSerializer.Serialize(value, Indented);
    }

    private static bool IsTextBlock(JsonElement e) =>
        e.ValueKind == JsonValueKind.Object &&
        Property(e, "type") is { ValueKind: JsonValueKind.String } type && type.GetString() == "text" &&
        Property(e, "text") is { ValueKind: JsonValueKind.String };

    /// <summary>
    /// İçerik JSON ise (dil modelleri çoğu zaman ```json ... ``` içinde döndürür) çözülmüş hali, değilse null.
    /// </summary>
    public static JsonDocument? TryParseJson(string content)
    {
        var text = content.Trim();
        if (Fence().Match(text) is { Success: true } fence)
            text = fence.Groups["body"].Value.Trim();
        if (!(text.StartsWith('{') || text.StartsWith('[')))
        {
            // Metnin içinde tek bir JSON nesnesi varsa ("İşte sonuç: {...}") onu al.
            var start = text.IndexOf('{');
            var end = text.LastIndexOf('}');
            if (start < 0 || end <= start)
                return null;
            text = text[start..(end + 1)];
        }

        try
        {
            return JsonDocument.Parse(text);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>İçeriği panelde gösterilecek satırlara çevirir: JSON ise alan alan, değilse düz metin.</summary>
    public static List<AnalysisLine> ToLines(string content)
    {
        using var doc = TryParseJson(content);
        if (doc is null)
            return [new AnalysisLine(0, null, content.Trim())];
        var lines = new List<AnalysisLine>();
        AddValue(lines, doc.RootElement, null, 0);
        return lines;
    }

    /// <summary>Panoya kopyalamak için: JSON ise girintili "Ad: değer" satırları, değilse metnin kendisi.</summary>
    public static string ToPlainText(IEnumerable<AnalysisLine> lines) => string.Join(Environment.NewLine, lines.Select(l =>
    {
        var indent = new string(' ', l.Depth * 2);
        if (l.IsHeader)
            return $"{indent}{l.Key}:";
        var value = l.Value.ReplaceLineEndings(Environment.NewLine + indent + "  ");
        return l.Key is null ? indent + value : $"{indent}{l.Key}: {value}";
    }));

    /// <summary>Girintili JSON (ham yanıtı göstermek için); JSON değilse olduğu gibi.</summary>
    public static string Pretty(string body)
    {
        if (!AnalysisRequestBuilder.LooksLikeJson(body))
            return body;
        try
        {
            using var doc = JsonDocument.Parse(body);
            return JsonSerializer.Serialize(doc.RootElement, Indented);
        }
        catch (JsonException)
        {
            return body;
        }
    }

    private static void AddValue(List<AnalysisLine> lines, JsonElement value, string? key, int depth)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
            {
                var props = value.EnumerateObject().ToList();
                if (props.Count == 0)
                {
                    lines.Add(new AnalysisLine(depth, key, "—"));
                    return;
                }

                var inner = depth;
                if (key is not null)
                {
                    lines.Add(new AnalysisLine(depth, key, "", IsHeader: true));
                    inner++;
                }

                foreach (var p in props)
                    AddValue(lines, p.Value, Humanize(p.Name), inner);
                return;
            }

            case JsonValueKind.Array:
            {
                var items = value.EnumerateArray().ToList();
                if (items.Count == 0)
                {
                    lines.Add(new AnalysisLine(depth, key, "—"));
                    return;
                }

                if (items.All(IsScalar))
                {
                    var values = items.Select(Scalar).ToList();
                    var joined = string.Join(", ", values);
                    // Kısa listeler tek satırda, uzunlar madde madde.
                    lines.Add(new AnalysisLine(depth, key, joined.Length <= 80 && values.All(v => !v.Contains('\n'))
                        ? joined
                        : string.Join("\n", values.Select(v => "• " + v))));
                    return;
                }

                var inner = depth;
                if (key is not null)
                {
                    lines.Add(new AnalysisLine(depth, key, "", IsHeader: true));
                    inner++;
                }

                for (var i = 0; i < items.Count; i++)
                    AddValue(lines, items[i], $"{i + 1}.", inner);
                return;
            }

            default:
                lines.Add(new AnalysisLine(depth, key, Scalar(value)));
                return;
        }
    }

    private static bool IsScalar(JsonElement e) => e.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array);

    private static string Scalar(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => e.GetString() ?? "",
        JsonValueKind.True => "Evet",
        JsonValueKind.False => "Hayır",
        JsonValueKind.Null => "—",
        _ => e.GetRawText(),
    };

    /// <summary>"dava_turu" → "Dava turu", "davaTuru" → "Dava turu".</summary>
    public static string Humanize(string name)
    {
        var spaced = Regex.Replace(name.Replace('_', ' ').Replace('-', ' '), "(?<=[a-zçğıöşü])(?=[A-ZÇĞİÖŞÜ])", " ").Trim();
        if (spaced.Length == 0)
            return name;
        var lower = spaced.Contains(' ') || spaced != name ? spaced.ToLower(System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) : spaced;
        return char.ToUpper(lower[0], System.Globalization.CultureInfo.GetCultureInfo("tr-TR")) + lower[1..];
    }
}
