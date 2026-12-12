using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Xml.Linq;
using PDFtoImage;
using SkiaSharp;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis;
using UglyToad.PdfPig.DocumentLayoutAnalysis.PageSegmenter;
using UglyToad.PdfPig.DocumentLayoutAnalysis.ReadingOrderDetector;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.DocumentLayoutAnalysis.WordExtractor;

namespace Narity.PdfFidelity;

public static class PdfInspection
{
    // Maximum baseline distance, in points, between the first word of a line and any other word on that line.
    private const double LineTolerance = 2;

    public static readonly NearestNeighbourWordExtractor WordExtractor = new(
        new NearestNeighbourWordExtractor.NearestNeighbourWordExtractorOptions
        {
            Filter = (pivot, candidate) =>
                !string.IsNullOrWhiteSpace(candidate.Value)
                && Math.Abs(pivot.PointSize - candidate.PointSize) < 0.01
                && string.Equals(BaseFont(pivot.FontName), BaseFont(candidate.FontName), StringComparison.Ordinal),
        }
    );

    public sealed record Word(string Text, double XMin, double YMin, double XMax, double YMax);

    public static int PageCount(byte[] pdf)
    {
        using PdfDocument document = PdfDocument.Open(pdf);
        return document.NumberOfPages;
    }

    /// <summary>Returns each page's words in line order: lines from top to bottom by baseline, words from left to
    /// right. The order depends only on positions, not on how a segmenter groups words into blocks.</summary>
    public static List<List<Word>> LineWords(byte[] pdf, int lastPage) =>
        ReadLines(PdfInput.MediaBox(pdf, lastPage), lastPage);

    internal static List<List<Word>> ReadLines(byte[] pdf, int lastPage, CancellationToken cancellationToken = default)
    {
        using PdfDocument document = PdfDocument.Open(pdf);
        int last = Math.Min(lastPage, document.NumberOfPages);
        var pages = new List<List<Word>>();
        for (int number = 1; number <= last; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pages.Add(PageWords(document.GetPage(number)));
        }
        return pages;
    }

    internal static List<Word> PageWords(Page page) =>
        OrderByLine(
            page.GetWords(WordExtractor)
                .Where(word => !string.IsNullOrWhiteSpace(word.Text))
                .Select(word => (page.Height - word.Letters[0].StartBaseLine.Y, ToWord(page, word)))
        );

    /// <summary>Orders words by line. A line starts at the highest unassigned word and takes every word within
    /// <see cref="LineTolerance"/> of that first word's baseline. Each line then reads from left to right.</summary>
    public static List<Word> OrderByLine(IEnumerable<(double Baseline, Word Word)> items)
    {
        var sorted = items.OrderBy(item => item.Baseline).ThenBy(item => item.Word.XMin).ToList();
        var ordered = new List<Word>(sorted.Count);
        int start = 0;
        while (start < sorted.Count)
        {
            int end = start + 1;
            while (end < sorted.Count && sorted[end].Baseline - sorted[start].Baseline <= LineTolerance)
            {
                end++;
            }
            ordered.AddRange(sorted.Skip(start).Take(end - start).Select(item => item.Word).OrderBy(word => word.XMin));
            start = end;
        }
        return ordered;
    }

    public static Word ToWord(Page page, UglyToad.PdfPig.Content.Word word)
    {
        double left = double.PositiveInfinity,
            bottom = double.PositiveInfinity;
        double right = double.NegativeInfinity,
            top = double.NegativeInfinity;
        foreach (Letter letter in word.Letters)
        {
            var box = letter.GlyphRectangleLoose;
            Include(box.TopLeft);
            Include(box.TopRight);
            Include(box.BottomLeft);
            Include(box.BottomRight);
        }
        return new Word(word.Text, left, page.Height - top, right, page.Height - bottom);

        void Include(PdfPoint point)
        {
            left = Math.Min(left, point.X);
            right = Math.Max(right, point.X);
            bottom = Math.Min(bottom, point.Y);
            top = Math.Max(top, point.Y);
        }
    }

    // A PDF can embed one font as several subsets (for example Latin and Greek glyphs).
    // A word must not split where its glyphs change subset.
    // The subset tag is six uppercase letters and a plus sign, for example "AAAAAC+Arial".
    public static string? BaseFont(string? name) =>
        name is { Length: > 7 } && name[6] == '+' && name.AsSpan(0, 6).IndexOfAnyExceptInRange('A', 'Z') < 0
            ? name[7..]
            : name;

    public static List<PdfComparison.Gray> Rasterize(byte[] pdf, int pages) =>
        Render(PdfInput.MediaBox(pdf, pages), pages);

    internal static List<PdfComparison.Gray> Render(byte[] pdf, int pages)
    {
        var result = new List<PdfComparison.Gray>();
        for (int page = 0; page < pages; page++)
        {
            result.Add(RenderPage(pdf, page));
        }
        return result;
    }

    [SuppressMessage(
        "Interoperability",
        "CA1416",
        Justification = "The runtime guard limits PDFtoImage calls to supported macOS, Linux, and Windows hosts."
    )]
    internal static PdfComparison.Gray RenderPage(byte[] pdf, int page)
    {
        using var stream = new MemoryStream(pdf);
        using var bitmap =
            OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() || OperatingSystem.IsWindows()
                ? Conversion.ToImage(
                    stream,
                    page: page,
                    options: new RenderOptions(Dpi: 72, WithAnnotations: true, WithFormFill: true)
                )
                : throw new PlatformNotSupportedException("PDF rasterization requires macOS, Linux, or Windows.");
        return Grayscale(bitmap);
    }

    internal static PdfComparison.Gray Grayscale(SKBitmap bitmap)
    {
        static byte Gray(byte r, byte g, byte b) => (byte)Math.Round(0.299 * r + 0.587 * g + 0.114 * b);

        int width = bitmap.Width,
            height = bitmap.Height;
        var pixels = new byte[checked(width * height)];
        if (bitmap.ColorType is SKColorType.Bgra8888 or SKColorType.Rgba8888)
        {
            int red = bitmap.ColorType == SKColorType.Bgra8888 ? 2 : 0;
            int blue = 2 - red;
            int stride = bitmap.RowBytes;
            bool premultiplied = bitmap.AlphaType == SKAlphaType.Premul;
            var bytes = bitmap.GetPixelSpan();
            for (int y = 0; y < height; y++)
            {
                int offset = y * stride;
                for (int x = 0; x < width; x++, offset += 4)
                {
                    if (premultiplied && bytes[offset + 3] != 255)
                    {
                        // Let Skia undo premultiplication with its own rounding rules.
                        var color = bitmap.GetPixel(x, y);
                        pixels[y * width + x] = Gray(color.Red, color.Green, color.Blue);
                    }
                    else
                    {
                        pixels[y * width + x] = Gray(bytes[offset + red], bytes[offset + 1], bytes[offset + blue]);
                    }
                }
            }
        }
        else
        {
            var colors = bitmap.Pixels;
            for (int i = 0; i < pixels.Length; i++)
            {
                var color = colors[i];
                pixels[i] = Gray(color.Red, color.Green, color.Blue);
            }
        }
        return new PdfComparison.Gray(width, height, pixels);
    }

    private static readonly UnsupervisedReadingOrderDetector ReadingOrder = new(
        spatialReasoningRule: UnsupervisedReadingOrderDetector.SpatialReasoningRules.RowWise,
        useRenderingOrder: false
    );

    public sealed record Image(double XPpi, double YPpi);

    public static string Color(Letter letter)
    {
        (double red, double green, double blue) = letter.Color.ToRGBValues();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"#{(int)Math.Round(red * 255):x2}{(int)Math.Round(green * 255):x2}{(int)Math.Round(blue * 255):x2}"
        );
    }

    public static List<List<Word>> Words(byte[] pdf, int firstPage = 1, int? lastPage = null)
    {
        using PdfDocument document = PdfDocument.Open(PdfInput.MediaBox(pdf, lastPage));
        int last = Math.Min(lastPage ?? document.NumberOfPages, document.NumberOfPages);
        ArgumentOutOfRangeException.ThrowIfLessThan(firstPage, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(firstPage, document.NumberOfPages);
        var pages = new List<List<Word>>();
        for (int number = firstPage; number <= last; number++)
        {
            Page page = document.GetPage(number);
            // Keep narrow table cells in their row instead of treating each cell as a text column.
            var segmenter = new RecursiveXYCut(
                new RecursiveXYCut.RecursiveXYCutOptions { MinimumWidth = page.Width / 3 }
            );
            pages.Add([
                .. ReadingOrder
                    .Get(segmenter.GetBlocks(page.GetWords(WordExtractor)))
                    .SelectMany(block => RowWords(block))
                    .Select(word => ToWord(page, word)),
            ]);
        }
        return pages;
    }

    // Merge overlapping lines before ordering cells; font metrics can split one table heading into two lines.
    private static IEnumerable<UglyToad.PdfPig.Content.Word> RowWords(TextBlock block)
    {
        var lines = block.TextLines.OrderByDescending(line => line.BoundingBox.Top).ToList();
        while (lines.Count > 0)
        {
            TextLine first = lines[0];
            var row = lines
                .Where(line =>
                    ReferenceEquals(first, line)
                    || Math.Min(first.BoundingBox.Top, line.BoundingBox.Top)
                        - Math.Max(first.BoundingBox.Bottom, line.BoundingBox.Bottom)
                        >= Math.Min(first.BoundingBox.Height, line.BoundingBox.Height) / 2
                )
                .ToList();
            foreach (var word in row.SelectMany(line => line.Words).OrderBy(word => word.BoundingBox.Left))
            {
                yield return word;
            }
            foreach (TextLine line in row)
            {
                lines.Remove(line);
            }
        }
    }

    public static string BoundingBoxes(byte[] pdf, int firstPage = 1, int? lastPage = null)
    {
        var root = new XElement("doc");
        foreach (List<Word> words in Words(pdf, firstPage, lastPage))
        {
            root.Add(
                new XElement(
                    "page",
                    new XAttribute("number", firstPage++),
                    words.Select(word => new XElement(
                        "word",
                        new XAttribute("xMin", word.XMin.ToString("F6", CultureInfo.InvariantCulture)),
                        new XAttribute("yMin", word.YMin.ToString("F6", CultureInfo.InvariantCulture)),
                        new XAttribute("xMax", word.XMax.ToString("F6", CultureInfo.InvariantCulture)),
                        new XAttribute("yMax", word.YMax.ToString("F6", CultureInfo.InvariantCulture)),
                        word.Text
                    ))
                )
            );
        }
        return root.ToString();
    }

    public static string Text(byte[] pdf, int? page = null, bool raw = false)
    {
        using PdfDocument document = PdfDocument.Open(pdf);
        var text = new StringBuilder();
        int first = page ?? 1;
        int last = page ?? document.NumberOfPages;
        ArgumentOutOfRangeException.ThrowIfLessThan(first, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(first, document.NumberOfPages);
        for (int number = first; number <= last; number++)
        {
            Page current = document.GetPage(number);
            text.Append(raw ? current.Text : ContentOrderTextExtractor.GetText(current));
            text.Append('\f');
        }
        return text.ToString();
    }

    public static List<Image> Images(byte[] pdf)
    {
        using PdfDocument document = PdfDocument.Open(PdfInput.MediaBox(pdf, null));
        return
        [
            .. document
                .GetPages()
                .SelectMany(page => page.GetImages())
                .Select(image => new Image(
                    image.WidthInSamples * 72 / image.BoundingBox.Width,
                    image.HeightInSamples * 72 / image.BoundingBox.Height
                )),
        ];
    }
}
