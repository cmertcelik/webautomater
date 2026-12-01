using WebAutomater.Core.Documents;

namespace WebAutomater.Tests;

/// <summary>PDF görüntüleyicide fareyle yazı seçme ve kopyalama.</summary>
public class PdfTextSelectionTests : IDisposable
{
    private const string Number = "10000000146";
    private readonly string _dir = Directory.CreateTempSubdirectory("wa-sel").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private PdfDocument Open(int rotate, params string[] pages)
    {
        var path = Path.Combine(_dir, $"p{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, TestPdf.Create(rotate, pages));
        return PdfDocument.Open(path);
    }

    private static PdfRect NumberRect(PdfDocument doc)
    {
        var start = doc.ExtractText(0).IndexOf(Number, StringComparison.Ordinal);
        return Assert.Single(doc.GetTextBounds(0, [(start, Number.Length)])[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void Double_click_on_number_selects_the_number_for_any_rotation(int rotate)
    {
        using var doc = Open(rotate, $"TC {Number}");
        var layout = doc.GetTextLayout(0);
        var r = NumberRect(doc);

        var (start, end) = layout.WordAt((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);
        Assert.Equal(Number, layout.GetText(start, end));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void Dragging_across_the_number_selects_exactly_it(int rotate)
    {
        using var doc = Open(rotate, $"TC {Number}");
        var layout = doc.GetTextLayout(0);
        var r = NumberRect(doc);
        var horizontal = rotate is 0 or 180;
        var (cx, cy) = ((r.Left + r.Right) / 2, (r.Top + r.Bottom) / 2);

        // Numaranın iki ucundan biraz içeride bırakılan fare: ilk ve son haneler ortalarından geçildiği için dahil.
        int Caret(double towardStart) => horizontal
            ? layout.CaretAt(cx + towardStart * (r.Right - r.Left) / 2, cy)
            : layout.CaretAt(cx, cy + towardStart * (r.Bottom - r.Top) / 2);

        var a = Caret(-1.0);
        var b = Caret(1.0);
        Assert.Equal(Number, layout.GetText(Math.Min(a, b), Math.Max(a, b)));

        // Seçim boyası numaranın üstünde.
        var rect = Assert.Single(layout.GetSelectionRects(a, b));
        Assert.True(rect.Left <= r.Left + 1 && rect.Right >= r.Right - 1 && rect.Top <= r.Top + 1 && rect.Bottom >= r.Bottom - 1,
            $"Seçim {rect}, numara {r}");
    }

    [Fact]
    public void Dragging_from_outside_the_text_selects_the_whole_line()
    {
        using var doc = Open(0, $"TC {Number}");
        var layout = doc.GetTextLayout(0);
        var (w, _) = doc.GetPageSize(0);
        var r = NumberRect(doc);
        var y = (r.Top + r.Bottom) / 2;

        Assert.Equal($"TC {Number}", layout.GetText(layout.CaretAt(0, y), layout.CaretAt(w, y)));
        Assert.Equal($"TC {Number}", layout.GetText(layout.CaretAt(0, 0), layout.CaretAt(w, 842)));
        Assert.True(layout.IsOverText((r.Left + r.Right) / 2, y));
        Assert.False(layout.IsOverText(5, 5));
    }

    [Fact]
    public void Scanned_page_without_text_is_empty()
    {
        using var doc = Open(0, "");
        var layout = doc.GetTextLayout(0);
        Assert.False(layout.HasText);
        Assert.Equal(0, layout.CaretAt(100, 100));
        Assert.Equal("", layout.GetText(0, layout.Count));
    }

    // Sayfadan bağımsız: iki satırlık elle kurulmuş düzen. PDFium satır sonunu kutusuz "\r" "\n" olarak verir.
    private static PdfTextLayout TwoLines()
    {
        var chars = new List<string>();
        var boxes = new List<PdfRect?>();
        void Line(string text, double top)
        {
            for (var i = 0; i < text.Length; i++)
            {
                chars.Add(text[i].ToString());
                boxes.Add(text[i] == ' ' ? null : new PdfRect(10 + i * 10, top, 18 + i * 10, top + 12));
            }
        }

        Line("Ali Veli", 100);
        chars.Add("\r");
        boxes.Add(null);
        chars.Add("\n");
        boxes.Add(null);
        Line("Ankara", 120);
        return new PdfTextLayout(chars, boxes);
    }

    [Fact]
    public void Multi_line_selection_keeps_single_line_breaks_and_one_rect_per_line()
    {
        var layout = TwoLines();
        var start = layout.CaretAt(45, 106); // "Veli"nin ortasından önce: V'nin önü
        var end = layout.CaretAt(500, 126);  // ikinci satırın sonu
        Assert.Equal("Veli\nAnkara", layout.GetText(start, end));
        Assert.Equal(2, layout.GetSelectionRects(start, end).Count);
        Assert.Equal("Ali Veli\nAnkara", layout.GetText(0, layout.Count));
    }

    [Fact]
    public void Point_between_lines_goes_to_the_nearest_line()
    {
        var layout = TwoLines();
        Assert.Equal(0, layout.CaretAt(0, 90));        // üstte, solda: metnin başı
        Assert.Equal(layout.Count, layout.CaretAt(900, 200)); // altta, sağda: metnin sonu
        var (s, e) = layout.LineAt(30, 125);
        Assert.Equal("Ankara", layout.GetText(s, e));
        var (ws, we) = layout.WordAt(14, 104);
        Assert.Equal("Ali", layout.GetText(ws, we));
    }

    [Fact]
    public void Reversed_range_and_hyphen_marker_are_handled()
    {
        var layout = new PdfTextLayout(["a", "\u0002", "b"], [new PdfRect(0, 0, 5, 10), null, new PdfRect(6, 0, 11, 10)]);
        Assert.Equal("a-b", layout.GetText(3, 0));
    }
}

/// <summary>Yazıların PDF'teki çizim sırası karışık olsa da seçim ve kopyalama ekrandaki okuma sırasıyla.</summary>
public class PdfReadingOrderTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("wa-order").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private PdfDocument Open(int rotate, string stream)
    {
        var path = Path.Combine(_dir, $"p{Guid.NewGuid():N}.pdf");
        File.WriteAllBytes(path, TestPdf.FromStreams(rotate, stream));
        return PdfDocument.Open(path);
    }

    private static string Text(string s) => $"BT /F1 12 Tf {s} ET";

    // Dilekçe: gövde önce, sonra sağ üstteki tarih, en sonda ortadaki başlık ve soldaki konu çiziliyor.
    private const string Petition =
        "BT /F1 12 Tf 1 0 0 1 72 600 Tm (Ilgi dilekce ile talebimi arz ederim.) Tj ET " +
        "BT /F1 12 Tf 1 0 0 1 72 585 Tm (Geregini saygilarimla rica ederim.) Tj ET " +
        "BT /F1 12 Tf 1 0 0 1 430 760 Tm (Tarih: 01.02.2026) Tj ET " +
        "BT /F1 12 Tf 1 0 0 1 220 720 Tm (ANKARA VALILIGINE) Tj ET " +
        "BT /F1 12 Tf 1 0 0 1 72 680 Tm (Konu: Bilgi edinme) Tj ET " +
        "BT /F1 12 Tf 1 0 0 1 400 500 Tm (Ali Veli) Tj ET";

    [Theory]
    [InlineData(0)]
    [InlineData(90)]
    [InlineData(180)]
    [InlineData(270)]
    public void Text_is_in_reading_order_for_any_rotation(int rotate)
    {
        using var doc = Open(rotate, Petition);
        var layout = doc.GetTextLayout(0);
        var lines = layout.GetText(0, layout.Count).Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        Assert.Equal(
            ["Tarih: 01.02.2026", "ANKARA VALILIGINE", "Konu: Bilgi edinme", "Ilgi dilekce ile talebimi arz ederim.",
                "Geregini saygilarimla rica ederim.", "Ali Veli"],
            lines);
    }

    [Fact]
    public void Selection_running_into_the_next_lines_indent_copies_no_trailing_spaces()
    {
        using var doc = Open(0, Petition);
        var layout = doc.GetTextLayout(0);
        var all = layout.GetText(0, layout.Count);
        var start = all.IndexOf("Geregini", StringComparison.Ordinal);
        // Fare bir sonraki satırın ("Ali Veli", sağa girintili) solunda bırakıldı: imleç yazısının önünde.
        var end = all.IndexOf("Ali Veli", StringComparison.Ordinal);

        var raw = layout.GetText(start, end);
        Assert.EndsWith("    ", raw);
        Assert.Equal("Geregini saygilarimla rica ederim.", PdfTextLayout.Tidy(raw));
        Assert.Equal("a\n  b\n\nc", PdfTextLayout.Tidy("\n  \na   \n  b\n \nc  \n\n   "));
    }

    [Fact]
    public void Indentation_and_paragraph_gaps_are_kept()
    {
        using var doc = Open(0, Petition);
        var layout = doc.GetTextLayout(0);
        var lines = layout.GetText(0, layout.Count).Split('\n');

        int Indent(string text) => lines.Single(l => l.Contains(text)).TakeWhile(c => c == ' ').Count();
        Assert.Equal(0, Indent("Konu"));
        Assert.True(Indent("Tarih") > Indent("ANKARA"), "Tarih başlıktan daha sağda olmalı");
        Assert.True(Indent("ANKARA") > 10);
        // Başlık ile konu arasında boş satır var; gövdenin iki satırı arasında yok.
        var konu = Array.FindIndex(lines, l => l.Contains("Konu"));
        Assert.Equal("", lines[konu - 1].Trim());
        var body = Array.FindIndex(lines, l => l.Contains("Ilgi"));
        Assert.Contains("Geregini", lines[body + 1]);
    }

    [Fact]
    public void Right_part_drawn_before_left_part_on_the_same_line_is_reordered()
    {
        // Aynı satır: önce sağdaki tarih, sonra soldaki sayı çiziliyor (tek metin nesnesi, satır sonu yok).
        using var doc = Open(0, Text("1 0 0 1 400 700 Tm (01.02.2026) Tj 1 0 0 1 72 700 Tm (Sayi: 12345) Tj"));
        var layout = doc.GetTextLayout(0);
        var text = layout.GetText(0, layout.Count).Trim();
        Assert.StartsWith("Sayi: 12345", text);
        Assert.EndsWith("01.02.2026", text);
        Assert.Matches("12345 {5,}01", text);
    }

    [Fact]
    public void Dragging_from_top_to_bottom_selects_in_reading_order()
    {
        using var doc = Open(0, Petition);
        var layout = doc.GetTextLayout(0);
        var (w, h) = doc.GetPageSize(0);
        // Sayfanın en üstünden "Konu" satırının sonuna kadar: gövde (dosyada önce çizilen) seçime girmez.
        var konuY = h - 680 - 4;
        var text = layout.GetText(layout.CaretAt(0, 0), layout.CaretAt(w, konuY));
        Assert.Contains("Tarih", text);
        Assert.Contains("ANKARA", text);
        Assert.EndsWith("Konu: Bilgi edinme", text);
        Assert.DoesNotContain("Ilgi", text);
    }

    [Fact]
    public void Every_character_with_a_box_is_kept_once()
    {
        string[] chars = ["b", "\r", "\n", "a", " ", "c"];
        PdfRect?[] boxes = [new PdfRect(100, 100, 106, 112), null, null, new PdfRect(10, 100, 16, 112), null, new PdfRect(10, 130, 16, 142)];
        var (outChars, outBoxes) = PdfReadingOrder.Arrange(chars, boxes);
        Assert.Equal(3, outBoxes.Count(b => b is not null));
        var text = string.Concat(outChars);
        Assert.Matches("^a +b\n+c$", text);
    }
}
