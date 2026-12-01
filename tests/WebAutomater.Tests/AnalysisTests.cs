using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using WebAutomater.Core.Analysis;
using WebAutomater.Core.Documents;

namespace WebAutomater.Tests;

public class AnalysisRequestTests
{
    private static readonly AnalysisInput Input = new("34765-vesayet", "34765", ["/x/34765 ana döküman.pdf"],
        "Satır \"bir\"\nC:\\yol\tşğü");

    [Fact]
    public void Json_body_escapes_text_and_keeps_turkish_characters()
    {
        var body = AnalysisRequestBuilder.BuildBody("""{"m":"x","content":"Dosya {group} ({number}) {files}: {text}"}""", Input);
        using var doc = JsonDocument.Parse(body);
        Assert.Equal("Dosya 34765-vesayet (34765) 34765 ana döküman.pdf: Satır \"bir\"\nC:\\yol\tşğü",
            doc.RootElement.GetProperty("content").GetString());
        Assert.Contains("şğü", body);
    }

    [Fact]
    public void Plain_body_is_substituted_as_is_and_url_is_escaped()
    {
        Assert.Equal("metin: " + Input.Text, AnalysisRequestBuilder.BuildBody("metin: { text }", Input));
        var settings = new AnalysisApiSettings
        {
            Endpoint = "https://api.ornek/analiz?grup={group}",
            Headers = "Authorization: Bearer abc\n# yorum\n\nContent-Type: application/json; charset=utf-8\nX-Ek:  değer ",
            Body = """{"t":"{text}"}""",
        };
        using var request = AnalysisRequestBuilder.Build(settings, Input);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://api.ornek/analiz?grup=34765-vesayet", request.RequestUri!.ToString());
        Assert.Equal("Bearer abc", request.Headers.Authorization!.ToString());
        Assert.Equal("değer", request.Headers.GetValues("X-Ek").Single());
        Assert.Equal("application/json", request.Content!.Headers.ContentType!.MediaType);
    }

    [Fact]
    public void Validation_reports_missing_endpoint_bad_json_bad_headers_and_missing_placeholder()
    {
        var (errors, warnings) = AnalysisRequestBuilder.Validate(new AnalysisApiSettings
        {
            Endpoint = "",
            Headers = "bozuk satır",
            Body = """{"content": {text}}""",
        });
        Assert.Contains(errors, e => e.Contains("API adresini"));
        Assert.Contains(errors, e => e.Contains("Başlıklar 1. satır"));
        Assert.Contains(errors, e => e.Contains("geçerli JSON değil"));
        Assert.Empty(warnings);

        var (ok, missing) = AnalysisRequestBuilder.Validate(new AnalysisApiSettings { Endpoint = "https://a.b/c", Body = """{"x":1}""" });
        Assert.Empty(ok);
        Assert.Contains(missing, w => w.Contains("{text}"));
    }

    [Fact]
    public void Claude_example_is_valid()
    {
        var example = AnalysisRequestBuilder.ClaudeExample(new AnalysisApiSettings());
        var (errors, warnings) = AnalysisRequestBuilder.Validate(example);
        Assert.Empty(errors);
        Assert.Empty(warnings);
        using var doc = JsonDocument.Parse(AnalysisRequestBuilder.BuildBody(example.Body, Input));
        Assert.Contains(Input.Text, doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString());
    }
}

public class AnalysisResponseTests
{
    [Fact]
    public void Extracts_dotted_paths_with_indexes_and_falls_back_to_name()
    {
        const string openAi = """{"choices":[{"message":{"role":"assistant","content":"merhaba"}}]}""";
        Assert.Equal(("merhaba", null), AnalysisResponseReader.Extract(openAi, "choices.0.message.content"));
        Assert.Equal(("merhaba", null), AnalysisResponseReader.Extract(openAi, "content"));
        Assert.NotNull(AnalysisResponseReader.Extract(openAi, "yok").Error);
        Assert.Equal((openAi, null), AnalysisResponseReader.Extract(openAi, ""));
        Assert.NotNull(AnalysisResponseReader.Extract("<html>", "content").Error);
    }

    [Fact]
    public void Joins_claude_text_blocks_and_skips_thinking()
    {
        const string claude = """
            {"content":[{"type":"thinking","thinking":""},{"type":"text","text":"```json\n{\"konu\":\"Vesayet\"}\n```"}],
             "stop_reason":"end_turn"}
            """;
        var (content, error) = AnalysisResponseReader.Extract(claude, "content");
        Assert.Null(error);
        Assert.Equal("```json\n{\"konu\":\"Vesayet\"}\n```", content);
        Assert.Equal([new AnalysisLine(0, "Konu", "Vesayet")], AnalysisResponseReader.ToLines(content!));
    }

    [Fact]
    public void Turns_json_into_readable_lines()
    {
        var lines = AnalysisResponseReader.ToLines("""
            Sonuç: {"dava_turu":"İflas","taraflar":[{"ad":"Ali","rol":"davacı"}],"etiketler":["a","b"],"acil":true,"notlar":[],"detay":{"tarih":"2025"}}
            """);
        Assert.Equal(
        [
            new AnalysisLine(0, "Dava turu", "İflas"),
            new AnalysisLine(0, "Taraflar", "", true),
            new AnalysisLine(1, "1.", "", true),
            new AnalysisLine(2, "Ad", "Ali"),
            new AnalysisLine(2, "Rol", "davacı"),
            new AnalysisLine(0, "Etiketler", "a, b"),
            new AnalysisLine(0, "Acil", "Evet"),
            new AnalysisLine(0, "Notlar", "—"),
            new AnalysisLine(0, "Detay", "", true),
            new AnalysisLine(1, "Tarih", "2025"),
        ], lines);
        Assert.Equal([new AnalysisLine(0, null, "düz metin")], AnalysisResponseReader.ToLines(" düz metin "));
        Assert.Contains("  Ad: Ali", AnalysisResponseReader.ToPlainText(lines));
    }
}

public class AnalysisGroupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wa-analiz").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private string Touch(string relative, string text = "x")
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, TestPdf.Create(text));
        return path;
    }

    [Theory]
    [InlineData("34765 Ana Döküman.pdf", true)]
    [InlineData("34765_ANA_DOKUMAN.pdf", true)]
    [InlineData("anadoküman-34765.PDF", true)]
    [InlineData("34765 ana döküman.udf", false)]
    [InlineData("34765 karar.pdf", false)]
    public void Recognizes_main_documents(string name, bool expected) =>
        Assert.Equal(expected, AnalysisRunner.IsMainDocument(name, AnalysisApiSettings.DefaultKeywords));

    [Fact]
    public void Finds_case_folders_and_their_main_documents_in_natural_order()
    {
        Touch("34765-vesayet/34765 ana döküman.pdf");
        Touch("34765-vesayet/34765 karar.pdf");
        Touch("100000/ana doküman 2.pdf");
        Touch("100000/ana doküman 10.pdf");
        Touch("99999/sadece karar.pdf");
        Touch("Diğer klasör/ana döküman.pdf");

        var groups = AnalysisRunner.FindGroups(_root, new GroupingOptions(5, 7), AnalysisApiSettings.DefaultKeywords);
        Assert.Equal(["34765-vesayet", "99999", "100000"], groups.Select(g => g.Name));
        Assert.Equal(["34765 ana döküman.pdf"], groups[0].MainDocuments.Select(Path.GetFileName));
        Assert.Empty(groups[1].MainDocuments);
        Assert.Equal(["ana doküman 2.pdf", "ana doküman 10.pdf"], groups[2].MainDocuments.Select(Path.GetFileName));

        // Seçili klasörün kendisi bir grup klasörüyse yalnızca o.
        var single = AnalysisRunner.FindGroups(Path.Combine(_root, "34765-vesayet"), new GroupingOptions(), AnalysisApiSettings.DefaultKeywords);
        Assert.Equal("34765", Assert.Single(single).Number);
    }

    [Fact]
    public void Extracts_text_of_several_documents_with_headers_and_limit()
    {
        var a = Touch("1/a ana döküman.pdf", "Birinci belge");
        var b = Touch("1/b ana döküman.pdf", "Ikinci belge");
        var (text, warnings) = AnalysisRunner.ExtractText([a, b], 0, CancellationToken.None);
        Assert.Empty(warnings);
        Assert.Contains("=== a ana döküman.pdf ===\nBirinci belge", text);
        Assert.Contains("=== b ana döküman.pdf ===\nIkinci belge", text);

        var (cut, cutWarnings) = AnalysisRunner.ExtractText([a], 5, CancellationToken.None);
        Assert.Equal("Birin", cut);
        Assert.Single(cutWarnings);
    }

    [Fact]
    public void Store_survives_reload_and_follows_renamed_folders()
    {
        var file = Path.Combine(_root, "sonuclar.json");
        var store = new AnalysisStore(file);
        var folder = Path.Combine(_root, "34765");
        store.Set(new AnalysisRecord(folder, "34765", DateTime.Now, ["a.pdf"], "iz", 200, "OK", "{}", "içerik", null, 1.5, []));
        Assert.True(store.Relocate(folder, Path.Combine(_root, "34765-vesayet")));
        store.Save();

        var loaded = new AnalysisStore(file);
        loaded.Load();
        Assert.Null(loaded.Get(folder));
        var record = loaded.Get(Path.Combine(_root, "34765-vesayet") + Path.DirectorySeparatorChar);
        Assert.Equal("34765-vesayet", record!.GroupName);
        Assert.True(record.IsSuccess);
    }

    [Fact]
    public void Store_removes_only_records_under_a_folder()
    {
        var store = new AnalysisStore(Path.Combine(_root, "sonuclar.json"));
        AnalysisRecord Record(string folder) =>
            new(folder, Path.GetFileName(folder), DateTime.Now, ["a.pdf"], "iz", 200, "OK", "{}", "içerik", null, 1, []);
        var cases = Path.Combine(_root, "davalar");
        store.Set(Record(Path.Combine(cases, "1")));
        store.Set(Record(Path.Combine(cases, "2")));
        store.Set(Record(Path.Combine(_root, "davalar-eski", "3")));

        Assert.Equal(2, store.CountUnder(cases));
        Assert.Equal(1, store.CountUnder(Path.Combine(cases, "1")));
        Assert.Equal(2, store.RemoveUnder(cases + Path.DirectorySeparatorChar));
        Assert.Equal(0, store.CountUnder(cases));
        Assert.NotNull(store.Get(Path.Combine(_root, "davalar-eski", "3")));
    }

    [Fact]
    public async Task Analyzes_a_group_against_an_api()
    {
        Touch("34765/34765 ana döküman.pdf", "Vesayet karari metni");
        using var api = new FakeLlmApi();
        var settings = new AnalysisApiSettings
        {
            Endpoint = api.Url,
            Headers = "x-api-key: gizli",
            Body = """{"messages":[{"role":"user","content":"{group}: {text}"}]}""",
            ResultField = "content",
        };
        var group = AnalysisRunner.FindGroups(_root, new GroupingOptions(), settings.MainDocumentKeywords).Single();
        using var client = AnalysisRunner.CreateClient(settings);
        var record = await AnalysisRunner.AnalyzeAsync(client, settings, group, CancellationToken.None);

        Assert.True(record.IsSuccess, record.Error);
        Assert.Equal(200, record.StatusCode);
        Assert.Equal("gizli", api.LastApiKey);
        Assert.Contains("34765: Vesayet karari metni", api.LastBody);
        Assert.Equal([new AnalysisLine(0, "Ozet", "34765: Vesayet karari metni")], AnalysisResponseReader.ToLines(record.Content!));
        Assert.Equal(AnalysisRunner.Fingerprint(group.MainDocuments), record.Fingerprint);

        api.Fail = true;
        var failed = await AnalysisRunner.AnalyzeAsync(client, settings, group, CancellationToken.None);
        Assert.False(failed.IsSuccess);
        Assert.Equal("HTTP 400 Bad Request: Geçersiz model", failed.Error);
    }

    /// <summary>Claude biçiminde cevap veren sahte API: gelen metni JSON içinde "ozet" olarak geri döndürür.</summary>
    private sealed class FakeLlmApi : IDisposable
    {
        private readonly HttpListener _listener = new();

        public FakeLlmApi()
        {
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            Url = $"http://127.0.0.1:{port}/v1/messages/";
            _listener.Prefixes.Add(Url);
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string Url { get; }

        public string LastBody { get; private set; } = "";

        public string? LastApiKey { get; private set; }

        public bool Fail { get; set; }

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext ctx;
                try
                {
                    ctx = await _listener.GetContextAsync();
                }
                catch (Exception)
                {
                    return;
                }

                LastBody = await new StreamReader(ctx.Request.InputStream, Encoding.UTF8).ReadToEndAsync();
                LastApiKey = ctx.Request.Headers["x-api-key"];
                string reply;
                if (Fail)
                {
                    ctx.Response.StatusCode = 400;
                    reply = """{"type":"error","error":{"type":"invalid_request_error","message":"Geçersiz model"}}""";
                }
                else
                {
                    using var doc = JsonDocument.Parse(LastBody);
                    var content = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
                    var inner = JsonSerializer.Serialize(new { ozet = content });
                    reply = JsonSerializer.Serialize(new { content = new object[] { new { type = "text", text = inner } } });
                }

                var bytes = Encoding.UTF8.GetBytes(reply);
                ctx.Response.ContentType = "application/json";
                await ctx.Response.OutputStream.WriteAsync(bytes);
                ctx.Response.Close();
            }
        }

        public void Dispose() => _listener.Close();
    }
}
