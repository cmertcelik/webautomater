namespace WebAutomater.Core.Documents;

/// <summary>
/// Sayfadaki karakterleri PDF dosyasındaki çizim sırasından ekrandaki okuma sırasına dizer.
/// <para>
/// PDF'te yazılar dosyaya istenen sırada konabilir: dilekçelerde tarih, konu, başlık, imza gibi parçalar çoğu zaman
/// gövde metninden önce ya da sonra çizilir. PDFium karakterleri bu çizim sırasıyla verdiği için fareyle seçip
/// kopyalanan metnin sırası karışır. Burada her parça sayfadaki yerine göre satırlara toplanır; satırlar yukarıdan
/// aşağıya, satırdaki parçalar soldan sağa dizilir. Parçalar arasındaki boşluk ve satırın girintisi boşluk
/// karakterleriyle, paragraf aralıkları boş satırla korunur; böylece metin başka bir yere sayfadaki düzenine yakın yapıştırılır.
/// </para>
/// <para>
/// Döndürülmüş yazılar (sayfa kenarındaki dikey damga, ters sayfa) kendi yönlerinde aynı şekilde dizilir;
/// sayfada en çok bulunan yöndeki yazı önce gelir.
/// </para>
/// </summary>
public static class PdfReadingOrder
{
    /// <summary>Girinti için en fazla boşluk: çok geniş sayfalarda satırlar anlamsız uzamasın.</summary>
    private const int MaxIndent = 100;

    /// <summary>Aynı satırdaki iki parça arasına konacak en fazla boşluk.</summary>
    private const int MaxGap = 60;

    private enum Direction { Right, Down, Left, Up }

    /// <summary>Yazı yönüne çevrilmiş kutu: U okuma yönü, V satırdan satıra ilerleme yönü.</summary>
    private readonly record struct Frame(double U1, double V1, double U2, double V2)
    {
        public double VCenter => (V1 + V2) / 2;
        public double Height => V2 - V1;
    }

    /// <summary>Aynı satırda kesintisiz akan karakterler.</summary>
    private sealed class Segment(Direction direction)
    {
        public Direction Direction { get; set; } = direction;
        public List<int> Indices { get; } = [];
        public double U1 { get; set; } = double.MaxValue;
        public double U2 { get; set; } = double.MinValue;
        public double V1 { get; set; } = double.MaxValue;
        public double V2 { get; set; } = double.MinValue;
        public double VCenter => (V1 + V2) / 2;
        public double Height => V2 - V1;
    }

    private sealed class Row
    {
        public List<Segment> Segments { get; } = [];
        public double V1 { get; set; } = double.MaxValue;
        public double V2 { get; set; } = double.MinValue;
    }

    /// <summary>
    /// Karakterleri okuma sırasına dizer. Dönen listelerde eklenen boşluk ve satır sonlarının kutusu yoktur (null).
    /// Kutusu olan her karakter sonuçta tam bir kez bulunur.
    /// </summary>
    public static (List<string> Chars, List<PdfRect?> Boxes) Arrange(IReadOnlyList<string> chars, IReadOnlyList<PdfRect?> boxes)
    {
        if (chars.Count != boxes.Count)
            throw new ArgumentException("Karakter ve kutu sayısı aynı olmalı.");

        var outChars = new List<string>(chars.Count + 64);
        var outBoxes = new List<PdfRect?>(chars.Count + 64);
        if (!boxes.Any(b => b is not null))
            return (outChars, outBoxes);

        var (charWidth, lineHeight) = MeasureFont(chars, boxes);
        var segments = BuildSegments(chars, boxes, charWidth);

        // Tek karakterlik parçaların yönü belli değil: sayfadaki ağırlıklı yön sayılır.
        var dominant = segments.Where(s => s.Indices.Count(i => boxes[i] is not null) > 1)
            .GroupBy(s => s.Direction)
            .OrderByDescending(g => g.Sum(s => s.Indices.Count))
            .Select(g => (Direction?)g.Key)
            .FirstOrDefault() ?? Direction.Right;
        foreach (var segment in segments.Where(s => s.Indices.Count(i => boxes[i] is not null) <= 1 && s.Direction != dominant))
        {
            segment.Direction = dominant;
            Measure(segment, boxes);
        }

        var groups = segments.GroupBy(s => s.Direction)
            .OrderByDescending(g => g.Key == dominant)
            .ThenByDescending(g => g.Sum(s => s.Indices.Count));
        var firstGroup = true;
        foreach (var group in groups)
        {
            if (!firstGroup)
                AddBreak(2);
            firstGroup = false;
            WriteGroup([.. group]);
        }

        return (outChars, outBoxes);

        void WriteGroup(List<Segment> group)
        {
            var rows = BuildRows(group);
            var left = rows.Min(r => r.Segments[0].U1);
            Row? previous = null;
            foreach (var row in rows)
            {
                if (previous is not null)
                {
                    // Satır aralığından belirgin büyük boşluk paragraf arası sayılır: boş satır.
                    var gap = row.V1 - previous.V2;
                    AddBreak(gap > lineHeight * 0.8 ? 2 : 1);
                }

                previous = row;
                AddSpaces(Spaces(row.Segments[0].U1 - left, MaxIndent, min: 0));
                for (var s = 0; s < row.Segments.Count; s++)
                {
                    var segment = row.Segments[s];
                    if (s > 0)
                        AddSpaces(Spaces(segment.U1 - row.Segments[s - 1].U2, MaxGap, min: 1));
                    foreach (var i in segment.Indices)
                    {
                        outChars.Add(chars[i]);
                        outBoxes.Add(boxes[i]);
                    }
                }
            }
        }

        int Spaces(double distance, int max, int min) =>
            Math.Clamp((int)Math.Round(distance / charWidth), min, max);

        void AddSpaces(int count)
        {
            for (var i = 0; i < count; i++)
            {
                outChars.Add(" ");
                outBoxes.Add(null);
            }
        }

        void AddBreak(int count)
        {
            for (var i = 0; i < count; i++)
            {
                outChars.Add("\n");
                outBoxes.Add(null);
            }
        }
    }

    /// <summary>Sayfadaki yazının ortanca harf genişliği ve satır yüksekliği (yöne göre çevrilmiş).</summary>
    private static (double CharWidth, double LineHeight) MeasureFont(IReadOnlyList<string> chars, IReadOnlyList<PdfRect?> boxes)
    {
        var widths = new List<double>();
        var heights = new List<double>();
        for (var i = 0; i < chars.Count; i++)
        {
            if (boxes[i] is not { } b || IsBlank(chars[i]))
                continue;
            var w = b.Right - b.Left;
            var h = b.Bottom - b.Top;
            // Döndürülmüş yazıda kutunun uzun kenarı satır yüksekliğidir.
            widths.Add(Math.Min(w, h));
            heights.Add(Math.Max(w, h));
        }

        if (widths.Count == 0)
            return (5, 12);
        widths.Sort();
        heights.Sort();
        return (Math.Max(widths[widths.Count / 2], 1), Math.Max(heights[heights.Count / 2], 1));
    }

    /// <summary>
    /// PDFium satırlarını parçalara böler: satır sonunda, yazı geriye ya da başka bir satıra atladığında,
    /// ya da iki harf arasında sütun boşluğu kadar açıklık olduğunda yeni parça başlar.
    /// </summary>
    private static List<Segment> BuildSegments(IReadOnlyList<string> chars, IReadOnlyList<PdfRect?> boxes, double charWidth)
    {
        var segments = new List<Segment>();
        var start = 0;
        for (var i = 0; i <= chars.Count; i++)
        {
            if (i < chars.Count && !IsLineBreak(chars[i]))
                continue;
            SplitLine(start, i);
            start = i + 1;
        }

        return segments;

        void SplitLine(int from, int to)
        {
            var direction = LineDirection(boxes, from, to);
            var current = new List<int>();
            Frame? last = null;
            for (var i = from; i < to; i++)
            {
                if (boxes[i] is { } box)
                {
                    var frame = ToFrame(box, direction);
                    if (last is { } prev && Breaks(prev, frame))
                    {
                        Flush(current, direction);
                        current = [];
                    }

                    // Sütunlar arasındaki boşluk karakterleri çizgiye dahil edilmez; açıklığı ölçmek için son harf tutulur.
                    if (!IsBlank(chars[i]))
                        last = frame;
                }

                current.Add(i);
            }

            Flush(current, direction);
        }

        bool Breaks(Frame prev, Frame next)
        {
            var height = Math.Max(Math.Min(prev.Height, next.Height), 1);
            // Başka satıra atlama: dikey merkezler yarım satırdan fazla uzak.
            if (Math.Abs(next.VCenter - prev.VCenter) > height * 0.5)
                return true;
            // Geriye atlama (bindirme payı bırakılarak) ya da sütun boşluğu.
            return next.U1 < prev.U1 - charWidth * 0.5 || next.U1 - prev.U2 > Math.Max(charWidth * 3, height * 1.2);
        }

        void Flush(List<int> indices, Direction direction)
        {
            // Parçanın başındaki ve sonundaki boşluklar yerine, satır kurulurken ölçülen boşluk konur.
            var first = 0;
            var last = indices.Count - 1;
            while (first <= last && Trimmable(indices[first]))
                first++;
            while (last >= first && Trimmable(indices[last]))
                last--;
            if (first > last)
                return;
            var segment = new Segment(direction);
            segment.Indices.AddRange(indices.GetRange(first, last - first + 1));
            Measure(segment, boxes);
            if (segment.U1 <= segment.U2)
                segments.Add(segment);
        }

        bool Trimmable(int i)
        {
            var c = chars[i];
            // Satır sonundaki kelime bölme tiresi korunur.
            if (c is "\u0002" or "￾")
                return false;
            return boxes[i] is null || IsBlank(c);
        }
    }

    private static void Measure(Segment segment, IReadOnlyList<PdfRect?> boxes)
    {
        segment.U1 = segment.V1 = double.MaxValue;
        segment.U2 = segment.V2 = double.MinValue;
        foreach (var i in segment.Indices)
        {
            if (boxes[i] is not { } box)
                continue;
            var f = ToFrame(box, segment.Direction);
            segment.U1 = Math.Min(segment.U1, f.U1);
            segment.U2 = Math.Max(segment.U2, f.U2);
            segment.V1 = Math.Min(segment.V1, f.V1);
            segment.V2 = Math.Max(segment.V2, f.V2);
        }
    }

    /// <summary>
    /// Satırın yazı yönü: ardışık harfler arasındaki adımların çoğunluğu. (İlk ve son harfe bakmak yetmez:
    /// sağdaki tarih soldaki konudan önce çizilmişse ilk harf sağda, son harf solda kalır.)
    /// </summary>
    private static Direction LineDirection(IReadOnlyList<PdfRect?> boxes, int from, int to)
    {
        Span<int> votes = stackalloc int[4];
        (double X, double Y)? previous = null;
        for (var i = from; i < to; i++)
        {
            if (boxes[i] is not { } b)
                continue;
            var center = ((b.Left + b.Right) / 2, (b.Top + b.Bottom) / 2);
            // Yalnızca komşu harfler arasındaki adımlar sayılır; başka satıra ya da sütuna atlama yönü bozmasın.
            var reach = Math.Max(b.Right - b.Left, b.Bottom - b.Top) * 2;
            if (previous is { } p)
            {
                double dx = center.Item1 - p.X, dy = center.Item2 - p.Y;
                if (Math.Abs(dx) + Math.Abs(dy) > 0.01 && Math.Sqrt(dx * dx + dy * dy) <= reach)
                    votes[(int)(Math.Abs(dx) >= Math.Abs(dy) ? dx > 0 ? Direction.Right : Direction.Left : dy > 0 ? Direction.Down : Direction.Up)]++;
            }

            previous = center;
        }

        var best = Direction.Right;
        for (var d = 1; d < 4; d++)
        {
            if (votes[d] > votes[(int)best])
                best = (Direction)d;
        }

        return best;
    }

    /// <summary>Kutuyu yazı yönüne çevirir: her yönde okuma soldan sağa, satırlar yukarıdan aşağıya olur.</summary>
    private static Frame ToFrame(PdfRect r, Direction direction) => direction switch
    {
        Direction.Right => new Frame(r.Left, r.Top, r.Right, r.Bottom),
        Direction.Left => new Frame(-r.Right, -r.Bottom, -r.Left, -r.Top),
        // Saat yönünde döndürülmüş: yukarıdan aşağı okunur, sonraki satır solda.
        Direction.Down => new Frame(r.Top, -r.Right, r.Bottom, -r.Left),
        // Saat yönünün tersine: aşağıdan yukarı okunur, sonraki satır sağda.
        _ => new Frame(-r.Bottom, r.Left, -r.Top, r.Right),
    };

    /// <summary>Parçaları satırlara toplar: dikeyde yeterince örtüşen ve yatayda çakışmayan parçalar aynı satırdır.</summary>
    private static List<Row> BuildRows(List<Segment> segments)
    {
        var rows = new List<Row>();
        foreach (var segment in segments.OrderBy(s => s.VCenter).ThenBy(s => s.U1))
        {
            var row = rows.Count > 0 && Fits(rows[^1], segment) ? rows[^1] : null;
            if (row is null)
            {
                row = new Row();
                rows.Add(row);
            }

            row.Segments.Add(segment);
            row.V1 = Math.Min(row.V1, segment.V1);
            row.V2 = Math.Max(row.V2, segment.V2);
        }

        foreach (var row in rows)
            row.Segments.Sort((a, b) => a.U1.CompareTo(b.U1));
        return rows;

        static bool Fits(Row row, Segment segment)
        {
            var overlapsSomeone = false;
            foreach (var other in row.Segments)
            {
                // Yatayda üst üste binen iki parça aynı satırda olamaz (ör. sıkışık iki satır).
                if (segment.U1 < other.U2 - 1 && other.U1 < segment.U2 - 1)
                    return false;
                var overlap = Math.Min(other.V2, segment.V2) - Math.Max(other.V1, segment.V1);
                if (overlap >= Math.Min(other.Height, segment.Height) * 0.5)
                    overlapsSomeone = true;
            }

            return overlapsSomeone;
        }
    }

    private static bool IsLineBreak(string c) => c is "\r" or "\n" or "\r\n";

    private static bool IsBlank(string c) => string.IsNullOrWhiteSpace(c);
}
