using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using SkiaSharp;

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
);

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

    private sealed record PageImages(
        string? Reference,
        string? Candidate,
        string? Overlay,
        PdfComparison.Gray? ReferenceRaster,
        PdfComparison.Gray? CandidateRaster
    );

    public static IReadOnlyList<PagePdf> Split(byte[] pdf)
    {
        using var stream = new MemoryStream(PdfInput.MediaBox(pdf, null));
        using PdfDocument source = PdfReader.Open(stream, PdfDocumentOpenMode.Import);
        var pages = new List<PagePdf>();
        foreach (PdfPage page in source.Pages)
        {
            using var single = new PdfDocument();
            single.AddPage(page);
            using var output = new MemoryStream();
            single.Save(output, closeStream: false);
            bool quarterTurn = Math.Abs(page.Rotate % 180) == 90;
            pages.Add(
                new(
                    output.ToArray(),
                    quarterTurn ? page.Height.Point : page.Width.Point,
                    quarterTurn ? page.Width.Point : page.Height.Point
                )
            );
        }
        return pages;
    }

    [SuppressMessage(
        "Design",
        "CA1031",
        Justification = "Every page must retain a result, including pages that a PDF library cannot process."
    )]
    public static DocumentResult ComparePages(
        IReadOnlyList<PagePdf> reference,
        IReadOnlyList<PagePdf> candidate,
        string artifacts,
        string prefix,
        bool strict,
        CancellationToken cancellationToken = default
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
        for (int index = 0; index < Math.Max(reference.Count, candidate.Count); index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PagePdf? first = index < reference.Count ? reference[index] : null;
            PagePdf? second = index < candidate.Count ? candidate[index] : null;
            try
            {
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

                List<PdfComparison.Word> firstWords = PdfComparison.LineWords(first.Bytes, 1)[0];
                List<PdfComparison.Word> secondWords = PdfComparison.LineWords(second.Bytes, 1)[0];
                int matched = PdfComparison.CommonSubsequenceLength(firstWords, secondWords);
                int total = Math.Max(firstWords.Count, secondWords.Count);
                var distances = PdfComparison.UniqueWordDistances(firstWords, secondWords).ToList();
                var ink = PdfComparison.MeasureInk(images.ReferenceRaster!, images.CandidateRaster!);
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
                );
            }
            catch (Exception exception)
            {
                pages.Add(
                    new(
                        index + 1,
                        "comparison-error:" + exception.GetBaseException().GetType().Name,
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
        bool identical = pages.Count > 0 && pages.All(page => page.Status == "passed");

        return new(
            identical ? "passed" : "failed",
            identical ? null : "page-differences",
            reference.Count,
            candidate.Count,
            pages,
            measured == 0 ? null
                : totalWords == 0 ? 100
                : 100.0 * matchedWords / totalWords,
            PdfComparison.Median(wordDistances),
            measured == 0 ? null : 100 * totalInk.F1
        );
    }

    private static PageImages Images(string artifacts, string prefix, PagePdf? reference, PagePdf? candidate)
    {
        PdfComparison.Gray? first = reference is null ? null : PdfInspection.Rasterize(reference.Bytes, 1)[0];
        PdfComparison.Gray? second = candidate is null ? null : PdfInspection.Rasterize(candidate.Bytes, 1)[0];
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
        return new(firstPath, secondPath, overlayPath, first, second);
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
