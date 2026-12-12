using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using TextDocument = UglyToad.PdfPig.PdfDocument;

namespace Narity.PdfFidelity;

public sealed record PageResult(
    int Page,
    string Status,
    double? Text,
    double? Drift,
    double? Ink,
    double? ReferenceWidth,
    double? ReferenceHeight,
    double? CandidateWidth,
    double? CandidateHeight,
    string? ReferenceImage,
    string? CandidateImage,
    string? OverlayImage
)
{
    /// <summary>False when neither page has words. Null when the pair was not measured.</summary>
    public bool? TextMeasurable { get; init; }
}

public sealed record DocumentResult(
    string Status,
    string? Reason,
    int ReferencePages,
    int CandidatePages,
    IReadOnlyList<PageResult> Pages,
    double? Text,
    double? Drift,
    double? Ink
);

/// <summary>Measure every page, retaining page sizes, missing pages and individual failures.</summary>
public static class PageComparison
{
    public sealed record PagePdf(byte[] Bytes, double Width, double Height);

    private sealed record PageData(
        double Width,
        double Height,
        PdfComparison.Gray Raster,
        List<PdfComparison.Word> Words
    );

    private sealed record PageImages(string? Reference, string? Candidate, string? Overlay);

    public static IReadOnlyList<PagePdf> Split(byte[] pdf) => Split(pdf, default);

    public static IReadOnlyList<PagePdf> Split(byte[] pdf, CancellationToken cancellationToken)
    {
        pdf = PdfInput.MediaBox(pdf, null, cancellationToken);
        using var stream = new MemoryStream(pdf);
        using PdfDocument source = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        var pages = new List<PagePdf>();
        var catalog = source.Internals.Catalog.Elements;
        bool keepCatalog = catalog.ContainsKey("/OCProperties") || catalog.ContainsKey("/AcroForm");
        for (int index = 0; index < source.PageCount; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PdfPage page = source.Pages[index];
            bool quarterTurn = Math.Abs(page.Rotate % 180) == 90;
            double width = quarterTurn ? page.Height.Point : page.Width.Point;
            double height = quarterTurn ? page.Width.Point : page.Height.Point;
            if (source.PageCount == 1)
            {
                pages.Add(new((byte[])pdf.Clone(), width, height));
                break;
            }
            using var original = keepCatalog ? new MemoryStream(pdf) : null;
            using var single = original is null
                ? new PdfDocument()
                : PdfReader.Open(original, PdfDocumentOpenMode.Modify);
            if (keepCatalog)
            {
                for (int i = single.PageCount - 1; i >= 0; i--)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (i != index)
                    {
                        single.Pages.RemoveAt(i);
                    }
                }
            }
            else
            {
                single.AddPage(page);
            }
            using var output = new MemoryStream();
            single.Save(output, closeStream: false);
            pages.Add(new(output.ToArray(), width, height));
        }
        return pages;
    }

    /// <summary>Compare pages by index without removing layers or form data from the source PDFs.</summary>
    public static DocumentResult CompareDocuments(
        byte[] reference,
        byte[] candidate,
        string artifacts,
        string prefix,
        bool strict,
        CancellationToken cancellationToken = default
    )
    {
        var unsupported = new HashSet<int>();
        reference = PdfInput.MediaBox(reference, null, cancellationToken, i => unsupported.Add(i));
        candidate = PdfInput.MediaBox(candidate, null, cancellationToken, i => unsupported.Add(i));
        using var first = TextDocument.Open(reference);
        using var second = TextDocument.Open(candidate);
        return Compare(
            first.NumberOfPages,
            second.NumberOfPages,
            index => ReadPage(first, reference, index, unsupported),
            index => ReadPage(second, candidate, index, unsupported),
            artifacts,
            prefix,
            strict,
            cancellationToken
        );
    }

    private static PageData ReadPage(TextDocument document, byte[] pdf, int index, HashSet<int>? unsupported = null)
    {
        if (unsupported?.Contains(index) == true)
        {
            PdfInput.RejectScale(index);
        }
        var page = document.GetPage(index + 1);
        var words = PdfInspection.PageWords(page).ConvertAll(w => new PdfComparison.Word(w.Text, w.XMin, w.YMin));
        return new PageData(page.Width, page.Height, PdfInspection.RenderPage(pdf, index), words);
    }

    private static PageData ReadPage(PagePdf page)
    {
        byte[] bytes = PdfInput.MediaBox(page.Bytes, 1);
        using var document = TextDocument.Open(bytes);
        return ReadPage(document, bytes, 0) with { Width = page.Width, Height = page.Height };
    }

    public static DocumentResult ComparePages(
        IReadOnlyList<PagePdf> reference,
        IReadOnlyList<PagePdf> candidate,
        string artifacts,
        string prefix,
        bool strict,
        CancellationToken cancellationToken = default
    ) =>
        Compare(
            reference.Count,
            candidate.Count,
            index => ReadPage(reference[index]),
            index => ReadPage(candidate[index]),
            artifacts,
            prefix,
            strict,
            cancellationToken
        );

    [SuppressMessage(
        "Design",
        "CA1031",
        Justification = "Every page must retain a result, including pages that a PDF library cannot process."
    )]
    private static DocumentResult Compare(
        int referenceCount,
        int candidateCount,
        Func<int, PageData> reference,
        Func<int, PageData> candidate,
        string artifacts,
        string prefix,
        bool strict,
        CancellationToken cancellationToken
    )
    {
        foreach (string part in prefix.Split('/'))
        {
            if (part is "" or "." or ".." || part.Contains('\\') || part.Contains(':'))
            {
                throw new ArgumentException("Expected a relative image prefix.", nameof(prefix));
            }
        }
        var pages = new List<PageResult>();
        long matchedWords = 0;
        long totalWords = 0;
        var wordDistances = new List<double>();
        PdfComparison.InkCounts totalInk = default;
        int measured = 0;
        for (int index = 0; index < Math.Max(referenceCount, candidateCount); index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PageData? first = null;
            PageData? second = null;
            try
            {
                first = index < referenceCount ? reference(index) : null;
                cancellationToken.ThrowIfCancellationRequested();
                second = index < candidateCount ? candidate(index) : null;
                cancellationToken.ThrowIfCancellationRequested();
                string pagePrefix = prefix + "/page" + (index + 1).ToString(CultureInfo.InvariantCulture);
                PageImages images = Images(artifacts, pagePrefix, first, second);
                if (first is null || second is null)
                {
                    pages.Add(
                        new(
                            index + 1,
                            first is null ? "missing-reference-page" : "missing-candidate-page",
                            null,
                            null,
                            null,
                            first?.Width,
                            first?.Height,
                            second?.Width,
                            second?.Height,
                            images.Reference,
                            images.Candidate,
                            images.Overlay
                        )
                    );
                    continue;
                }

                List<PdfComparison.Word> firstWords = first.Words;
                List<PdfComparison.Word> secondWords = second.Words;
                int matched = PdfComparison.CommonSubsequenceLength(firstWords, secondWords, cancellationToken);
                int total = Math.Max(firstWords.Count, secondWords.Count);
                var distances = PdfComparison.UniqueWordDistances(firstWords, secondWords).ToList();
                var ink = PdfComparison.MeasureInk(first.Raster, second.Raster);
                var comparison = new Comparison(
                    1,
                    1,
                    total == 0 ? 100 : 100.0 * matched / total,
                    PdfComparison.Median(distances),
                    100 * ink.F1
                );
                matchedWords += matched;
                totalWords += total;
                wordDistances.AddRange(distances);
                totalInk += ink;
                measured++;
                bool sameDimensions = first.Width == second.Width && first.Height == second.Height;
                bool passed =
                    sameDimensions
                    && (
                        strict
                            ? comparison.Text == 100 && (comparison.Drift is null or 0) && comparison.Ink == 100
                            : comparison.Text >= 80 && (comparison.Drift is null or <= 3)
                    );
                pages.Add(
                    new(
                        index + 1,
                        passed ? "passed"
                            : sameDimensions ? "different"
                            : "different-page-size",
                        comparison.Text,
                        comparison.Drift,
                        comparison.Ink,
                        first.Width,
                        first.Height,
                        second.Width,
                        second.Height,
                        images.Reference,
                        images.Candidate,
                        images.Overlay
                    )
                    {
                        TextMeasurable = total > 0,
                    }
                );
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                pages.Add(
                    new(
                        index + 1,
                        exception is NotSupportedException
                            ? "comparison-error:" + exception.Message
                            : "comparison-error:" + exception.GetBaseException().GetType().Name,
                        null,
                        null,
                        null,
                        first?.Width,
                        first?.Height,
                        second?.Width,
                        second?.Height,
                        null,
                        null,
                        null
                    )
                );
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        bool identical = pages.Count > 0 && pages.All(page => page.Status == "passed");

        return new(
            identical ? "passed" : "failed",
            identical ? null : "page-differences",
            referenceCount,
            candidateCount,
            pages,
            measured == 0 ? null
                : totalWords == 0 ? 100
                : 100.0 * matchedWords / totalWords,
            PdfComparison.Median(wordDistances),
            measured == 0 ? null : 100 * totalInk.F1
        );
    }

    private static PageImages Images(string artifacts, string prefix, PageData? reference, PageData? candidate)
    {
        PdfComparison.Gray? first = reference?.Raster;
        PdfComparison.Gray? second = candidate?.Raster;
        string? firstPath = first is null ? null : prefix + "-a-reference-black.png";
        string? secondPath = second is null ? null : prefix + "-b-candidate-blue.png";
        string? overlayPath = first is null || second is null ? null : prefix + "-c-overlay.png";
        if (first is not null && firstPath is not null)
        {
            SaveImage(artifacts, firstPath, first.Width, first.Height, (x, y) =>
            {
                byte value = first.Pixels[(y * first.Width) + x];
                return new SKColor(value, value, value);
            });
        }
        if (second is not null && secondPath is not null)
        {
            SaveImage(artifacts, secondPath, second.Width, second.Height, (x, y) =>
            {
                byte value = second.Pixels[(y * second.Width) + x];
                return new SKColor(value, value, 255);
            });
        }
        if (first is not null && second is not null && overlayPath is not null)
        {
            // The existing fidelity workflow paints candidate ink blue at 50% opacity over black reference ink.
            int width = Math.Max(first.Width, second.Width);
            int height = Math.Max(first.Height, second.Height);
            SaveImage(artifacts, overlayPath, width, height, (x, y) =>
            {
                byte value = x < first.Width && y < first.Height ? first.Pixels[(y * first.Width) + x] : (byte)255;
                byte other = x < second.Width && y < second.Height ? second.Pixels[(y * second.Width) + x] : (byte)255;
                double alpha = (255 - other) / 510.0;
                byte red = (byte)Math.Round(value * (1 - alpha));
                return new SKColor(red, red, (byte)Math.Round((value * (1 - alpha)) + (255 * alpha)));
            });
        }
        return new(firstPath, secondPath, overlayPath);
    }

    [SuppressMessage(
        "Interoperability",
        "CA1416",
        Justification = "The validation runner uses the same supported Linux/macOS/Windows raster path as PdfInspection."
    )]
    private static void SaveImage(
        string artifacts,
        string relative,
        int width,
        int height,
        Func<int, int, SKColor> color
    )
    {
        string path = Path.Combine(artifacts, relative);
        Directory.CreateDirectory(
            Path.GetDirectoryName(path) ?? throw new InvalidDataException("missing image directory")
        );
        using var bitmap = new SKBitmap(width, height);
        var pixels = new SKColor[checked(width * height)];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                pixels[(y * width) + x] = color(x, y);
            }
        }
        bitmap.Pixels = pixels;
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData data = image.Encode(SKEncodedImageFormat.Png, 100);
        using FileStream output = File.Create(path);
        data.SaveTo(output);
    }
}
