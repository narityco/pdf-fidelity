using Narity.PdfFidelity;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace PdfFidelity.Tests;

public sealed class ComparisonTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("pdf pairs ").FullName;

    private static byte[] Draw(int pages = 1, string word = "anchor", int x = 20, int y = 40, int change = 1)
    {
        using var pdf = new PdfDocumentBuilder();
        var font = pdf.AddStandard14Font(Standard14Font.Helvetica);
        for (int i = 1; i <= pages; i++)
        {
            var page = pdf.AddPage(200, 100);
            if (i != change)
            {
                page.AddText("anchor", 12, new PdfPoint(20, 40), font);
            }
            else if (word.Length > 0)
            {
                page.AddText(word, 12, new PdfPoint(x, y), font);
            }
        }
        return pdf.Build();
    }

    [Fact]
    public async Task CancellationPrecedesInputAndOutput()
    {
        var token = new CancellationToken(true);
        var pair = new PdfPair("pair", "absent1.pdf", "absent2.pdf");
        Assert.Throws<OperationCanceledException>(() => pair.Compare(token));
        Assert.Throws<OperationCanceledException>(() => PdfComparison.Compare([], [], token));
        Assert.Throws<OperationCanceledException>(() => PageComparison.Split([], token));
        Assert.Throws<OperationCanceledException>(() =>
            PageComparison.CompareDocuments([], [], root, "check", true, token)
        );
        Assert.Throws<OperationCanceledException>(() => ImageCommands.CreateImages(root, ["pair"], token));
        await Assert.ThrowsAsync<OperationCanceledException>(() => FidelityReport.CreateAsync([pair], root, token));
        Assert.Empty(Directory.GetFileSystemEntries(root));
    }

    [Fact]
    public void TrimmedWordComparisonMatchesFullSubsequenceTable()
    {
        var random = new Random(171);
        PdfComparison.Word[] Words() =>
            Enumerable
                .Range(0, random.Next(20))
                .Select(i => new PdfComparison.Word("abc"[random.Next(3)].ToString(), i, 0))
                .ToArray();

        for (int trial = 0; trial < 5000; trial++)
        {
            var a = Words();
            var b = Words();
            var table = new int[a.Length + 1, b.Length + 1];
            for (int i = 1; i <= a.Length; i++)
            {
                for (int j = 1; j <= b.Length; j++)
                {
                    table[i, j] =
                        a[i - 1].Text == b[j - 1].Text
                            ? table[i - 1, j - 1] + 1
                            : Math.Max(table[i, j - 1], table[i - 1, j]);
                }
            }
            Assert.Equal(table[a.Length, b.Length], PdfComparison.CommonSubsequenceLength(a, b));
        }
    }

    [Fact]
    public void InkUsesTheSharedAreaAndOnePixelTolerance()
    {
        var reference = new PdfComparison.Gray(3, 2, [0, 255, 159, 255, 255, 255]);
        var exact = new PdfComparison.Gray(3, 2, [0, 255, 159, 255, 255, 255]);
        var diagonal = new PdfComparison.Gray(3, 2, [255, 255, 255, 255, 0, 255]);
        var partial = new PdfComparison.Gray(3, 2, [0, 255, 160, 255, 255, 255]);
        var outside = new PdfComparison.Gray(4, 2, [255, 255, 255, 0, 255, 255, 255, 255]);
        Assert.Equal(1, PdfComparison.InkF1([reference], [exact]));
        Assert.Equal(1, PdfComparison.InkF1([reference], [diagonal]));
        Assert.Equal(2.0 / 3, PdfComparison.InkF1([reference], [partial]));
        Assert.Equal(0, PdfComparison.InkF1([reference], [outside]));
    }

    [Fact]
    public void ScoresSharedPagesAndKeepsBothPageCounts()
    {
        Assert.Equal(new Comparison(1, 2, 100, 0, 100), PdfComparison.Compare(Draw(), Draw(2)));
    }

    [Fact]
    public void ReportsDistanceInPointsAndInkDisagreement()
    {
        var comparison = PdfComparison.Compare(Draw(), Draw(x: 23, y: 44));
        Assert.Equal(100, comparison.Text);
        Assert.Equal(5, comparison.Drift!.Value, 4);
        Assert.True(comparison.Ink < 100);
    }

    [Fact]
    public void ChangedWordsHaveNoSharedAnchors()
    {
        var comparison = PdfComparison.Compare(Draw(), Draw(word: "changed"));
        Assert.Equal(0, comparison.Text);
        Assert.Null(comparison.Drift);
    }

    [Fact]
    public void BlankPagesHaveNoMeasurableDrift()
    {
        byte[] blank = Draw(word: "");
        Assert.Equal(new Comparison(1, 1, 100, null, 100), PdfComparison.Compare(blank, blank));
    }

    [Fact]
    public void RelaxedModeDistinguishesUnmeasuredTextFromAgreement()
    {
        using var pdf = new PdfDocumentBuilder();
        pdf.AddPage(200, 100).DrawRectangle(new PdfPoint(20, 40), 10, 10, lineWidth: 0, fill: true);
        byte[] marked = pdf.Build();
        byte[] blank = Draw(word: "");
        var relaxed = PageComparison.CompareDocuments(marked, blank, root, "relaxed", false);
        var page = Assert.Single(relaxed.Pages);
        Assert.False(page.TextMeasurable);
        Assert.Equal(0, page.Ink);
        Assert.Equal("passed", page.Status);
        Assert.Equal("failed", PageComparison.CompareDocuments(marked, blank, root, "strict", true).Status);
        var text = PageComparison.CompareDocuments(Draw(), Draw(), root, "text", false);
        Assert.True(text.Pages[0].TextMeasurable);
    }

    [Fact]
    public void TextAndInkSamplingLimitsAreIndependent()
    {
        var comparison = PdfComparison.Compare(Draw(11), Draw(11, "changed", change: 11));
        Assert.True(comparison.Text < 100);
        Assert.Equal(100, comparison.Ink);
        Assert.Equal(100, PdfComparison.Compare(Draw(31), Draw(31, "changed", change: 31)).Text);
    }

    [Fact]
    public async Task DirectReportPreviewsMatchDecodedPngPreviews()
    {
        string a = Path.Combine(root, "first.pdf");
        string b = Path.Combine(root, "second.pdf");
        await File.WriteAllBytesAsync(a, Draw(2));
        await File.WriteAllBytesAsync(b, Draw(2, x: 25));
        string output = Path.Combine(root, "report");
        await FidelityReport.CreateAsync([new PdfPair("pair", a, b)], output);
        var images = Directory.GetFiles(Path.Combine(output, "web"), "*.jpg");
        Assert.Equal(6, images.Length);
        var previews = images.ToDictionary(path => path, File.ReadAllBytes);
        ImageCommands.CreateImages(output, ["pair"]);
        foreach (var (path, preview) in previews)
        {
            Assert.Equal(preview, await File.ReadAllBytesAsync(path));
        }
    }

    [Fact]
    public async Task FailedRebuildPreservesExistingReport()
    {
        string input = Path.Combine(root, "first.pdf");
        await File.WriteAllBytesAsync(input, Draw());
        string output = Path.Combine(root, "report");
        await FidelityReport.CreateAsync([new PdfPair("pair", input, input)], output);
        string html = Path.Combine(output, "fidelity.html");
        byte[] before = await File.ReadAllBytesAsync(html);
        var files = Directory.GetFiles(output).Order().ToArray();
        File.Move(Path.Combine(output, "web", "pair-page1-ref.jpg"), Path.Combine(root, "missing.jpg"));
        await Assert.ThrowsAsync<FileNotFoundException>(() => FidelityReport.RebuildAsync(output));
        Assert.Equal(before, await File.ReadAllBytesAsync(html));
        Assert.Equal(files, Directory.GetFiles(output).Order());
    }

    [Fact]
    public async Task BatchProducesPortableReportsAndRejectsStaleOutput()
    {
        string file = Path.Combine(root, "pairs.json");
        await File.WriteAllTextAsync(
            file,
            """
            [
              {"id":"left","reference":"one.pdf","candidate":"two.pdf","short":"</script><script>unexpected"},
              {"id":"right","reference":"two.pdf","candidate":"two.pdf"}
            ]
            """
        );
        await File.WriteAllBytesAsync(Path.Combine(root, "one.pdf"), Draw());
        await File.WriteAllBytesAsync(Path.Combine(root, "two.pdf"), Draw(2));
        var pairs = PdfPair.Read(file);
        string output = Path.Combine(root, "result");
        await FidelityReport.CreateAsync(pairs, output);
        string[] rows = await File.ReadAllLinesAsync(Path.Combine(output, "metrics.tsv"));
        Assert.Equal(["METRIC\tleft\t1\t2\t100.0\t0.00\t100.0", "METRIC\tright\t2\t2\t100.0\t0.00\t100.0"], rows);
        Assert.Equal(8, Directory.GetFiles(Path.Combine(output, "diagnostics")).Length);
        Assert.Equal(9, Directory.GetFiles(Path.Combine(output, "web")).Length);
        await File.WriteAllTextAsync(Path.Combine(output, "findings.json"), """[{"t":"Page count differs"}]""");
        await FidelityReport.RebuildAsync(output);
        string html = await File.ReadAllTextAsync(Path.Combine(output, "fidelity.html"));
        Assert.Contains("Page count differs", html);
        Assert.Contains("data:image/jpeg;base64,", html);
        Assert.DoesNotContain("https://", html);
        Assert.DoesNotContain(root, html);
        Assert.DoesNotContain("</script><script>unexpected", html);
        await Assert.ThrowsAsync<IOException>(() => FidelityReport.CreateAsync(pairs, output));
    }

    [Theory]
    [InlineData("A")]
    [InlineData("../bad")]
    [InlineData("")]
    public void RejectsDuplicateOrUnsafeIds(string id)
    {
        Assert.Throws<InvalidDataException>(() => PdfPair.Validate([new("a", "a", "b"), new(id, "c", "d")]));
    }

    [Fact]
    public void AllPagesIncludesLateChangesAndMissingPages()
    {
        var result = PageComparison.ComparePages(
            PageComparison.Split(Draw(32)),
            PageComparison.Split(Draw(31, "changed", change: 31)),
            root,
            "images",
            strict: true
        );
        Assert.Equal("failed", result.Status);
        Assert.Equal("different", result.Pages[30].Status);
        Assert.Equal("missing-candidate-page", result.Pages[31].Status);
        Assert.Null(result.Pages[31].OverlayImage);
        Assert.Null(result.Pages[31].TextMeasurable);
        Assert.True(File.Exists(Path.Combine(root, result.Pages[31].ReferenceImage!)));
        Assert.True(result.Text < 100);
        Assert.True(result.Ink < 100);
    }

    [Fact]
    public void PageErrorsDoNotHideLaterMeasurements()
    {
        var pages = PageComparison.Split(Draw(2));
        var result = PageComparison.ComparePages(
            pages,
            [pages[0] with { Bytes = [] }, pages[1]],
            root,
            "checks",
            strict: true
        );
        Assert.StartsWith("comparison-error:", result.Pages[0].Status);
        Assert.Equal("passed", result.Pages[1].Status);
        Assert.Equal("failed", result.Status);
    }

    [Fact]
    public void InspectionProvidesWordBoundsAndText()
    {
        var pdf = Draw();
        Assert.Equal("anchor", Assert.Single(Assert.Single(PdfInspection.Words(pdf))).Text);
        Assert.Contains("anchor", PdfInspection.BoundingBoxes(pdf));
        Assert.Contains("anchor", PdfInspection.Text(pdf));
        Assert.Empty(PdfInspection.Images(pdf));
    }

    [Fact]
    public void RejectsPrefixesOutsideOutput()
    {
        Assert.Throws<ArgumentException>(() => PageComparison.ComparePages([], [], root, "../outside", true));
    }

    public void Dispose() => Directory.Delete(root, true);
}
