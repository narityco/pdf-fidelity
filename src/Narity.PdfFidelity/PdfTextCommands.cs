using System.Globalization;
using System.Text.Json;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using ComparisonInspection = Narity.PdfFidelity.PdfInspection;

namespace Narity.PdfFidelity;

public sealed record TextWord(string Text, double XMin, double YMin, double XMax, double YMax);

public sealed record TextPage(int Page, double Width, double Height, IReadOnlyList<TextWord> Words, string Text);

public static class PdfTextCommands
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static string Extract(string[] args, CancellationToken cancellationToken)
    {
        if (args.Length == 0)
        {
            throw new ArgumentException("Expected a PDF path.", nameof(args));
        }
        int? selectedPage = null;
        string format = "text";
        bool hasFormat = false;
        for (int index = 1; index < args.Length; index += 2)
        {
            if (index + 1 == args.Length)
            {
                throw new ArgumentException("Expected a value after each text option.", nameof(args));
            }
            switch (args[index])
            {
                case "--page" when selectedPage is null:
                    if (
                        !int.TryParse(args[index + 1], NumberStyles.None, CultureInfo.InvariantCulture, out int page)
                        || page <= 0
                    )
                    {
                        throw new ArgumentException("Page must be a positive integer.", nameof(args));
                    }
                    selectedPage = page;
                    break;
                case "--format" when !hasFormat && args[index + 1] is "text" or "json":
                    format = args[index + 1];
                    hasFormat = true;
                    break;
                default:
                    throw new ArgumentException(
                        "Expected --page <number> or --format text|json, each at most once.",
                        nameof(args)
                    );
            }
        }
        IReadOnlyList<TextPage> pages = Read(args[0], selectedPage, cancellationToken);
        return Format(pages, format);
    }

    public static void WriteBatch(IReadOnlyList<PdfPair> entries, string output, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PdfPair.Validate(entries);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(output);
        foreach (PdfPair entry in entries)
        {
            Write(entry.Reference, entry.Id + "-reference");
            Write(entry.Candidate, entry.Id + "-ours");
        }

        void Write(string path, string name)
        {
            IReadOnlyList<TextPage> pages = Read(path, null, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(output, name + ".txt"), Format(pages, "text"));
            cancellationToken.ThrowIfCancellationRequested();
            File.WriteAllText(Path.Combine(output, name + ".json"), Format(pages, "json"));
        }
    }

    private static string Format(IReadOnlyList<TextPage> pages, string format) =>
        format == "json"
            ? JsonSerializer.Serialize(pages, JsonOptions) + "\n"
            : string.Join("\f\n", pages.Select(page => page.Text.TrimEnd('\r', '\n'))) + "\n";

    public static IReadOnlyList<TextPage> Read(string path, int? selectedPage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using Stream input = PdfInput.OpenForMeasurement(path, selectedPage, cancellationToken);
        using PdfDocument document = PdfDocument.Open(input);
        if (selectedPage is <= 0 || selectedPage > document.NumberOfPages)
        {
            throw new ArgumentOutOfRangeException(nameof(selectedPage), "The selected page is outside the PDF.");
        }
        int first = selectedPage ?? 1;
        int last = selectedPage ?? document.NumberOfPages;
        var result = new List<TextPage>();
        for (int number = first; number <= last; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Page page = document.GetPage(number);
            List<ComparisonInspection.Word> words = ComparisonInspection.OrderByLine(
                page.GetWords(ComparisonInspection.WordExtractor)
                    .Where(word => !string.IsNullOrWhiteSpace(word.Text))
                    .Select(word => (page.Height - word.Letters[0].StartBaseLine.Y, ToDiagnosticWord(page, word)))
            );
            result.Add(
                new TextPage(
                    number,
                    page.Width,
                    page.Height,
                    [.. words.Select(word => new TextWord(word.Text, word.XMin, word.YMin, word.XMax, word.YMax))],
                    ContentOrderTextExtractor.GetText(page)
                )
            );
        }
        return result;
    }

    private static ComparisonInspection.Word ToDiagnosticWord(Page page, Word word)
    {
        // A rotated glyph needs all four corners for axis-aligned bounds.
        PdfPoint[] corners =
        [
            .. word.Letters.SelectMany(letter =>
                new[]
                {
                    letter.GlyphRectangleLoose.TopLeft,
                    letter.GlyphRectangleLoose.TopRight,
                    letter.GlyphRectangleLoose.BottomLeft,
                    letter.GlyphRectangleLoose.BottomRight,
                }
            ),
        ];
        return new ComparisonInspection.Word(
            word.Text,
            corners.Min(point => point.X),
            page.Height - corners.Max(point => point.Y),
            corners.Max(point => point.X),
            page.Height - corners.Min(point => point.Y)
        );
    }
}
