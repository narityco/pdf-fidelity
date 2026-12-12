using System.Globalization;
using System.Text;
using System.Text.Json;
using Narity.PdfFidelity;
using PdfSharp.Pdf.IO;
using SkiaSharp;
using UglyToad.PdfPig.Core;
using UglyToad.PdfPig.Fonts.Standard14Fonts;
using UglyToad.PdfPig.Writer;

namespace PdfFidelity.Tests;

public sealed class FidelityPdfTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("pdf-fidelity ").FullName;

    private string Pdf(string name, int pages, double rectangleX = 20, double width = 200, double height = 100)
    {
        using var document = new PdfDocumentBuilder();
        PdfDocumentBuilder.AddedFont font = document.AddStandard14Font(Standard14Font.Helvetica);
        for (int number = 1; number <= pages; number++)
        {
            PdfPageBuilder page = document.AddPage(width, height);
            page.AddText(number == 1 ? "First anchor" : "Second anchor", 12, new PdfPoint(10, 70), font);
            page.DrawRectangle(new PdfPoint(rectangleX, 20), 10, 10, lineWidth: 0, fill: true);
        }
        string path = Path.Combine(_root, name + ".pdf");
        File.WriteAllBytes(path, document.Build());
        return path;
    }

    [Theory]
    [InlineData(SKColorType.Bgra8888, SKAlphaType.Opaque)]
    [InlineData(SKColorType.Rgba8888, SKAlphaType.Opaque)]
    [InlineData(SKColorType.Bgra8888, SKAlphaType.Premul)]
    [InlineData(SKColorType.Rgba8888, SKAlphaType.Premul)]
    [InlineData(SKColorType.Gray8, SKAlphaType.Opaque)]
    public void GrayscaleMatchesSkiaForPaddedRowsAndTransparency(SKColorType format, SKAlphaType alpha)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(3, 2, format, alpha), 32);
        bitmap.Pixels =
        [
            SKColors.Red,
            SKColors.Blue,
            SKColors.White,
            SKColors.Black,
            new SKColor(71, 133, 239, 123),
            SKColors.Green,
        ];
        byte[] expected = bitmap
            .Pixels.Select(color => (byte)Math.Round(0.299 * color.Red + 0.587 * color.Green + 0.114 * color.Blue))
            .ToArray();
        Assert.Equal(expected, PdfInspection.Grayscale(bitmap).Pixels);
    }

    [Theory]
    [InlineData(null, 2)]
    [InlineData(1, 1)]
    [InlineData(99, 2)]
    public async Task Overlay_UnequalPageCounts_RendersOnlyRequestedSharedPages(int? limit, int expected)
    {
        string reference = Pdf("reference", 2);
        string candidate = Pdf("candidate", 3);
        string output = Path.Combine(_root, "overlay");

        await ImageCommands.OverlayAsync(reference, candidate, output, 72, limit, CancellationToken.None);

        Assert.Equal(expected * 3, Directory.GetFiles(output, "*.png").Length);
        Assert.True(File.Exists(Path.Combine(output, "page1-c-overlay.png")));
        Assert.False(
            File.Exists(
                Path.Combine(output, "page" + (expected + 1).ToString(CultureInfo.InvariantCulture) + "-c-overlay.png")
            )
        );
        Assert.Empty(Directory.GetFiles(output, "ref-*.png"));
        Assert.Empty(Directory.GetFiles(output, "cand-*.png"));
    }

    [Fact]
    public async Task Overlay_SeparateBlackRectangles_PreservesThreeViewColors()
    {
        string reference = Pdf("reference", 1);
        string candidate = Pdf("candidate", 1, rectangleX: 50);
        string output = Path.Combine(_root, "overlay");

        await ImageCommands.OverlayAsync(reference, candidate, output, 72, null, CancellationToken.None);

        using SKBitmap black = SKBitmap.Decode(Path.Combine(output, "page1-a-reference-black.png"));
        using SKBitmap blue = SKBitmap.Decode(Path.Combine(output, "page1-b-candidate-blue.png"));
        using SKBitmap overlay = SKBitmap.Decode(Path.Combine(output, "page1-c-overlay.png"));
        Assert.Equal(SKColors.Black, black.GetPixel(25, 75));
        Assert.Equal(SKColors.White, black.GetPixel(55, 75));
        Assert.Equal(SKColors.Blue, blue.GetPixel(55, 75));
        Assert.Equal(SKColors.White, blue.GetPixel(25, 75));
        Assert.Equal(SKColors.Black, overlay.GetPixel(25, 75));
        Assert.Equal(new SKColor(128, 128, 255), overlay.GetPixel(55, 75));
    }

    [Fact]
    public async Task Overlay_DifferentPageSizes_PadsToWhiteAtRequestedDpi()
    {
        string reference = Pdf("reference", 1);
        string candidate = Pdf("candidate", 1, width: 120, height: 160);
        string output = Path.Combine(_root, "overlay");

        await ImageCommands.OverlayAsync(reference, candidate, output, 144, null, CancellationToken.None);

        using SKBitmap overlay = SKBitmap.Decode(Path.Combine(output, "page1-c-overlay.png"));
        Assert.Equal(400, overlay.Width);
        Assert.Equal(320, overlay.Height);
        Assert.Equal(SKColors.White, overlay.GetPixel(390, 310));
        using var black = SKBitmap.Decode(Path.Combine(output, "page1-a-reference-black.png"));
        using var blue = SKBitmap.Decode(Path.Combine(output, "page1-b-candidate-blue.png"));
        Assert.Equal(SKColors.Black, black.GetPixel(50, 150));
        Assert.Equal(SKColors.Blue, blue.GetPixel(50, 270));
        Assert.Equal(SKColors.White, black.GetPixel(50, 270));
        Assert.Equal(SKColors.White, blue.GetPixel(350, 150));
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 0, 0)]
    [InlineData(false, 25, 30)]
    [InlineData(true, 25, 30)]
    public async Task Overlay_CroppedPdf_PreservesFullMediaBoxAndSourceBytes(bool inherited, int originX, int originY)
    {
        string reference = CroppedPdf("cropped", true, inherited, originX, originY);
        string candidate = CroppedPdf("uncropped", false, inherited, originX, originY);
        byte[] before = await File.ReadAllBytesAsync(reference);
        string output = Path.Combine(_root, "media-overlay");

        await ImageCommands.OverlayAsync(reference, candidate, output, 72, null, CancellationToken.None);

        using SKBitmap black = SKBitmap.Decode(Path.Combine(output, "page1-a-reference-black.png"));
        using SKBitmap blue = SKBitmap.Decode(Path.Combine(output, "page1-b-candidate-blue.png"));
        Assert.Equal(200, black.Width);
        Assert.Equal(100, black.Height);
        foreach ((int x, int y) in new[] { (15, 85), (65, 65), (185, 10) })
        {
            Assert.Equal(SKColors.Black, black.GetPixel(x, y));
            Assert.Equal(SKColors.Blue, blue.GetPixel(x, y));
        }
        Assert.Equal(before, await File.ReadAllBytesAsync(reference));
    }

    [Theory]
    [InlineData(90, 100, 200, 15, 15)]
    [InlineData(180, 200, 100, 185, 15)]
    [InlineData(270, 100, 200, 85, 185)]
    public async Task Overlay_CroppedRotatedPdf_PreservesMediaGeometry(
        int rotation,
        int width,
        int height,
        int x,
        int y
    )
    {
        string input = CroppedPdf("rotated-crop", true, false, 0, 0, rotation);
        string output = Path.Combine(_root, "rotated-crop");

        await ImageCommands.OverlayAsync(input, input, output, 72, null, CancellationToken.None);

        using SKBitmap black = SKBitmap.Decode(Path.Combine(output, "page1-a-reference-black.png"));
        Assert.Equal(width, black.Width);
        Assert.Equal(height, black.Height);
        Assert.Equal(SKColors.Black, black.GetPixel(x, y));
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 25, 0)]
    [InlineData(false, 25, 90)]
    [InlineData(true, 0, 270)]
    public async Task ScoresAndPagesUseMediaBox(bool inherited, int origin, int rotation)
    {
        string a = CroppedPdf("cropped", true, inherited, origin, origin, rotation);
        string b = CroppedPdf("full", false, inherited, origin, origin, rotation);
        byte[] first = await File.ReadAllBytesAsync(a);
        byte[] second = await File.ReadAllBytesAsync(b);
        Assert.Equal(new Comparison(1, 1, 100, 0, 100), PdfComparison.Compare(first, second));
        string output = Path.Combine(_root, "pages");
        Assert.Equal(0, await FidelityCli.RunAsync(["pages", a, b, output]));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "pages.json")));
        var result = json.RootElement.GetProperty("pages")[0];
        Assert.Equal("passed", result.GetProperty("status").GetString());
        using var image = SKBitmap.Decode(Path.Combine(output, result.GetProperty("referenceImage").GetString()!));
        Assert.Equal(rotation == 0 ? 200 : 100, image.Width);
        Assert.Equal(rotation == 0 ? 100 : 200, image.Height);
        Assert.Equal(first, await File.ReadAllBytesAsync(a));
    }

    [Fact]
    public void StrictModeDetectsInkOutsideTheCropBox()
    {
        byte[] Input(string name, string marks) =>
            File.ReadAllBytes(
                RawPdf(
                    name,
                    [
                        "<< /Type /Catalog /Pages 2 0 R >>",
                        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                        "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /CropBox [50 20 150 80] /Resources << >> /Contents 4 0 R >>",
                        FormattableString.Invariant($"<< /Length {marks.Length + 1} >>\nstream\n{marks}\nendstream"),
                    ]
                )
            );
        var marked = Input("mark", "10 10 10 10 re f");
        var blank = Input("blank", "");
        Assert.Equal(0, PdfComparison.Compare(marked, blank).Ink);
        var page = Assert.Single(PageComparison.CompareDocuments(marked, blank, _root, "outside", true).Pages);
        Assert.Equal("different", page.Status);
        Assert.Equal(0, page.Ink);
    }

    [Theory]
    [InlineData(0, null)]
    [InlineData(-1, null)]
    [InlineData(72, 0)]
    public async Task Overlay_InvalidDpiOrPageLimit_IsRejectedBeforeOpeningPdf(int dpi, int? pages) =>
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            ImageCommands.OverlayAsync("missing.pdf", "missing.pdf", _root, dpi, pages, CancellationToken.None)
        );

    [Fact]
    public async Task Overlay_Cancelled_DoesNotOpenPdfOrCreateOutput()
    {
        string output = Path.Combine(_root, "cancelled");

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            ImageCommands.OverlayAsync("missing.pdf", "missing.pdf", output, 72, null, new CancellationToken(true))
        );

        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public async Task OverlayRejectsExistingOutputWithoutReplacingFiles()
    {
        string output = Path.Combine(_root, "reuse");
        string input = Pdf("three", 3);
        await ImageCommands.OverlayAsync(input, input, output, 72, null, default);
        var original = Directory.GetFiles(output).ToDictionary(path => path, File.ReadAllBytes);
        Assert.Equal(9, original.Count);
        await Assert.ThrowsAsync<IOException>(() => ImageCommands.OverlayAsync(input, input, output, 144, 1, default));
        Assert.Equal(original.Count, Directory.GetFiles(output).Length);
        foreach (var (path, bytes) in original)
        {
            Assert.Equal(bytes, await File.ReadAllBytesAsync(path));
        }
    }

    [Fact]
    public async Task Overlay_InvalidPdf_DoesNotWriteImages()
    {
        string invalid = Path.Combine(_root, "invalid.pdf");
        await File.WriteAllTextAsync(invalid, "invalid PDF");
        string output = Path.Combine(_root, "invalid-overlay");

        await Assert.ThrowsAnyAsync<Exception>(() =>
            ImageCommands.OverlayAsync(invalid, invalid, output, 72, null, CancellationToken.None)
        );

        Assert.False(Directory.Exists(output));
    }

    [Fact]
    public void Text_SelectedPage_UsesTopLeftPointCoordinatesAndReadingOrder()
    {
        string input = Pdf("text", 2);

        TextPage page = Assert.Single(PdfTextCommands.Read(input, 2, CancellationToken.None));

        Assert.Equal(2, page.Page);
        Assert.Equal(200, page.Width);
        Assert.Equal(100, page.Height);
        Assert.Equal(["Second", "anchor"], page.Words.Select(word => word.Text), StringComparer.Ordinal);
        Assert.Equal(10, page.Words[0].XMin, precision: 3);
        Assert.InRange(page.Words[0].YMin, 15, 30);
        Assert.InRange(page.Words[0].YMax, 28, 35);
        Assert.True(page.Words[0].XMax > page.Words[0].XMin);
    }

    [Theory]
    [InlineData(90, 100, 200, 57.516, 60, 68.616, 96.684)]
    [InlineData(180, 200, 100, 103.316, 57.516, 140, 68.616)]
    [InlineData(270, 100, 200, 31.384, 103.316, 42.484, 140)]
    public void Text_RotatedPage_ReturnsAxisAlignedTopLeftBounds(
        int rotation,
        double width,
        double height,
        double xMin,
        double yMin,
        double xMax,
        double yMax
    )
    {
        const string Content = "BT /F1 12 Tf 60 60 Td (anchor) Tj ET\n";
        string input = RawPdf(
            "rotation",
            [
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                FormattableString.Invariant(
                    $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /Rotate {rotation} /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"
                ),
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
                FormattableString.Invariant($"<< /Length {Content.Length} >>\nstream\n{Content}endstream"),
            ]
        );

        TextPage page = Assert.Single(PdfTextCommands.Read(input, null, CancellationToken.None));
        TextWord word = Assert.Single(page.Words);

        Assert.Equal(width, page.Width);
        Assert.Equal(height, page.Height);
        Assert.Equal("anchor", word.Text);
        Assert.Equal(xMin, word.XMin, precision: 3);
        Assert.Equal(yMin, word.YMin, precision: 3);
        Assert.Equal(xMax, word.XMax, precision: 3);
        Assert.Equal(yMax, word.YMax, precision: 3);
        Assert.InRange(word.XMin, 0, word.XMax);
        Assert.InRange(word.YMin, 0, word.YMax);
        var bounds = Assert.Single(PdfInspection.LineWords(File.ReadAllBytes(input), 1)[0]);
        Assert.Equal(new PdfInspection.Word(word.Text, word.XMin, word.YMin, word.XMax, word.YMax), bounds);
    }

    [Theory]
    [InlineData(0, "1 0.2 0.1 1")]
    [InlineData(90, "1 0 0 1")]
    [InlineData(180, "1 0 0 1")]
    [InlineData(270, "1 0 0 1")]
    public void RotatedAndSkewedWordsRetainPointDrift(int rotation, string matrix)
    {
        byte[] Input(string name, string location)
        {
            string content = $"BT /F1 12 Tf {matrix} {location} Tm (anchor) Tj ET\n";
            return File.ReadAllBytes(
                RawPdf(
                    name,
                    [
                        "<< /Type /Catalog /Pages 2 0 R >>",
                        "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                        FormattableString.Invariant(
                            $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /Rotate {rotation} /Resources << /Font << /F1 4 0 R >> >> /Contents 5 0 R >>"
                        ),
                        "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
                        FormattableString.Invariant($"<< /Length {content.Length} >>\nstream\n{content}endstream"),
                    ]
                )
            );
        }
        byte[] first = Input("first", "60 60");
        var bounds = Assert.Single(PdfInspection.LineWords(first, 1)[0]);
        Assert.True(bounds.XMin < bounds.XMax && bounds.YMin < bounds.YMax);
        Assert.Equal(5, PdfComparison.Compare(first, Input("second", "63 64")).Drift!.Value, 4);
    }

    [Theory]
    [InlineData(false, 0, 0)]
    [InlineData(true, 0, 0)]
    [InlineData(false, 25, 30)]
    [InlineData(true, 25, 30)]
    public async Task Text_CroppedPdf_UsesMediaBoxCoordinatesAndPreservesOutsideText(
        bool inherited,
        int originX,
        int originY
    )
    {
        string input = CroppedPdf("cropped-text", true, inherited, originX, originY);
        byte[] before = await File.ReadAllBytesAsync(input);

        TextPage page = Assert.Single(PdfTextCommands.Read(input, null, CancellationToken.None));
        TextWord anchor = Assert.Single(page.Words, word => word.Text == "anchor");
        TextWord outside = Assert.Single(page.Words, word => word.Text == "outside");

        Assert.Equal(200, page.Width);
        Assert.Equal(100, page.Height);
        Assert.Equal(60, anchor.XMin, precision: 3);
        Assert.Equal(31.384, anchor.YMin, precision: 3);
        Assert.Equal(10, outside.XMin, precision: 3);
        Assert.Equal(76.384, outside.YMin, precision: 3);
        Assert.Contains("outside", page.Text, StringComparison.Ordinal);
        Assert.Equal(before, await File.ReadAllBytesAsync(input));
    }

    [Fact]
    public void Text_RotatedCroppedPdf_UsesRotatedMediaBoxCoordinates()
    {
        string input = CroppedPdf("rotated-cropped-text", true, false, 0, 0, rotation: 90);

        TextPage page = Assert.Single(PdfTextCommands.Read(input, null, CancellationToken.None));
        TextWord anchor = Assert.Single(page.Words, word => word.Text == "anchor");
        TextWord outside = Assert.Single(page.Words, word => word.Text == "outside");

        Assert.Equal(100, page.Width);
        Assert.Equal(200, page.Height);
        Assert.Equal(57.516, anchor.XMin, precision: 3);
        Assert.Equal(60, anchor.YMin, precision: 3);
        Assert.Equal(12.516, outside.XMin, precision: 3);
        Assert.Equal(10, outside.YMin, precision: 3);
    }

    [Fact]
    public void Text_AllPages_SeparatesTextAndEmitsJsonWordBoxes()
    {
        string input = Pdf("text", 2);
        string text = PdfTextCommands.Extract([input], CancellationToken.None);
        Assert.Contains("First anchor", text, StringComparison.Ordinal);
        Assert.Contains("\f\n", text, StringComparison.Ordinal);
        Assert.Contains("Second anchor", text, StringComparison.Ordinal);

        using JsonDocument json = JsonDocument.Parse(
            PdfTextCommands.Extract([input, "--format", "json"], CancellationToken.None)
        );
        Assert.Equal(2, json.RootElement.GetArrayLength());
        JsonElement word = json.RootElement[0].GetProperty("words")[0];
        Assert.Equal("First", word.GetProperty("text").GetString());
        Assert.Equal(10, word.GetProperty("xMin").GetDouble(), precision: 3);
        Assert.True(word.GetProperty("yMax").GetDouble() < 40);
    }

    [Theory]
    [InlineData("missing.pdf", "--page", "0")]
    [InlineData("missing.pdf", "--page", "-1")]
    [InlineData("missing.pdf", "--page", "one")]
    [InlineData("missing.pdf", "--page")]
    [InlineData("missing.pdf", "--format", "xml")]
    [InlineData("missing.pdf", "--format", "text", "--format", "json")]
    [InlineData("missing.pdf", "--page", "1", "--page", "2")]
    public void Text_InvalidOptions_AreRejectedBeforeOpeningPdf(params string[] args) =>
        Assert.Throws<ArgumentException>(() => PdfTextCommands.Extract(args, CancellationToken.None));

    [Fact]
    public void Text_PagePastDocument_IsRejected() =>
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            PdfTextCommands.Read(Pdf("text", 2), 3, CancellationToken.None)
        );

    [Fact]
    public void Text_Cancelled_DoesNotOpenPdf() =>
        Assert.Throws<OperationCanceledException>(() =>
            PdfTextCommands.Read("missing.pdf", null, new CancellationToken(true))
        );

    [Fact]
    public async Task Overlay_VisibleAnnotation_RendersItsAppearance()
    {
        string[] objects =
        [
            "<< /Type /Catalog /Pages 2 0 R >>",
            "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
            "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /CropBox [10 10 90 90] /Resources << >> /Contents 4 0 R /Annots [5 0 R] >>",
            "<< /Length 0 >>\nstream\nendstream",
            "<< /Type /Annot /Subtype /Square /Rect [20 20 30 30] /F 4 /AP << /N 6 0 R >> >>",
            "<< /Type /XObject /Subtype /Form /BBox [0 0 10 10] /Resources << >> /Length 24 >>\nstream\n1 0 0 rg 0 0 10 10 re f\nendstream",
        ];
        string input = RawPdf("annotation", objects);
        string output = Path.Combine(_root, "annotation");

        await ImageCommands.OverlayAsync(input, input, output, 72, null, CancellationToken.None);

        using SKBitmap reference = SKBitmap.Decode(Path.Combine(output, "page1-a-reference-black.png"));
        Assert.Equal(new SKColor(76, 76, 76), reference.GetPixel(25, 75));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Read_EmptyUserPasswordWithEditingRestriction_PreservesTextAndMediaGeometry(bool cropped)
    {
        string input = RestrictedPdf(CroppedPdf("readable-source", cropped, false, 0, 0), "readable");
        byte[] before = await File.ReadAllBytesAsync(input);
        string output = Path.Combine(_root, "readable-overlay");

        TextPage page = Assert.Single(PdfTextCommands.Read(input, null, CancellationToken.None));
        await ImageCommands.OverlayAsync(input, input, output, 72, null, CancellationToken.None);

        Assert.Equal(200, page.Width);
        Assert.Equal(100, page.Height);
        Assert.Contains(page.Words, word => word.Text == "anchor");
        Assert.Contains(page.Words, word => word.Text == "outside");
        using SKBitmap black = SKBitmap.Decode(Path.Combine(output, "page1-a-reference-black.png"));
        Assert.Equal(200, black.Width);
        Assert.Equal(100, black.Height);
        Assert.Equal(SKColors.Black, black.GetPixel(15, 85));
        Assert.Equal(before, await File.ReadAllBytesAsync(input));
    }

    [Theory]
    [InlineData(0, 2)]
    [InlineData(90, 2)]
    [InlineData(270, 1.5)]
    public async Task MeasurementsRejectUnsupportedPhysicalScale(int rotation, double unit)
    {
        string Input(double scale) =>
            RawPdf(
                "unit-" + scale.ToString(CultureInfo.InvariantCulture),
                [
                    "<< /Type /Catalog /Pages 2 0 R >>",
                    "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                    FormattableString.Invariant(
                        $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /Rotate {rotation} /UserUnit {scale} /Resources << >> >>"
                    ),
                ]
            );

        string normal = Input(1);
        string scaled = Input(unit);
        var a = File.ReadAllBytes(normal);
        var b = File.ReadAllBytes(scaled);
        Assert.Equal("passed", PageComparison.CompareDocuments(a, a, _root, "normal", true).Status);
        Assert.Throws<NotSupportedException>(() => PdfComparison.Compare(a, b));
        Assert.Throws<NotSupportedException>(() => PageComparison.Split(b));
        Assert.Throws<NotSupportedException>(() => PdfTextCommands.Read(scaled, 1, default));
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            ImageCommands.OverlayAsync(normal, scaled, Path.Combine(_root, "scaled"), 72, null, default)
        );
        string output = Path.Combine(_root, "pages");
        Assert.Equal(1, await FidelityCli.RunAsync(["pages", normal, scaled, output]));
        Assert.Contains("/UserUnit", await File.ReadAllTextAsync(Path.Combine(output, "pages.json")));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(1.5)]
    public void Input_RestrictedCroppedPdf_PreservesNumericUserUnit(double unit)
    {
        string source = RawPdf(
            "unit-source",
            [
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                FormattableString.Invariant(
                    $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /CropBox [50 20 150 80] /UserUnit {unit} /Resources << >> /Contents 4 0 R >>"
                ),
                "<< /Length 0 >>\nstream\nendstream",
            ]
        );
        string input = RestrictedPdf(source, "restricted-unit");

        using Stream stream = PdfInput.OpenMediaBox(input, null, CancellationToken.None);
        using PdfSharp.Pdf.PdfDocument document = PdfReader.Open(stream, PdfDocumentOpenMode.Import);

        Assert.Equal(unit, document.Pages[0].Elements.GetReal("/UserUnit"));
    }

    [Fact]
    public void Input_RestrictedCroppedPdf_PreservesAllPageIndicesAndRequestedLimit()
    {
        string source = RawPdf(
            "page-order-source",
            [
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 80] /Resources << >> /Contents 6 0 R >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /CropBox [50 20 150 80] /Resources << >> /Contents 6 0 R >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 300 120] /CropBox [25 10 175 90] /Resources << >> /Contents 6 0 R >>",
                "<< /Length 0 >>\nstream\nendstream",
            ]
        );
        string input = RestrictedPdf(source, "restricted-page-order");

        using Stream stream = PdfInput.OpenMediaBox(input, 2, CancellationToken.None);
        using PdfSharp.Pdf.PdfDocument document = PdfReader.Open(stream, PdfDocumentOpenMode.Import);

        Assert.Equal(3, document.PageCount);
        Assert.Equal(100, document.Pages[0].MediaBox.Width);
        Assert.Equal(200, document.Pages[1].MediaBox.Width);
        Assert.Equal(300, document.Pages[2].MediaBox.Width);
        Assert.Equal(200, document.Pages[1].CropBoxReadOnly.Width);
        Assert.Equal(150, document.Pages[2].CropBoxReadOnly.Width);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Overlay_CroppedWidget_RetainsItsAppearance(bool restricted)
    {
        const string Appearance = "1 0 0 rg 0 0 10 10 re f\n";
        string input = RawPdf(
            "widget",
            [
                "<< /Type /Catalog /Pages 2 0 R /AcroForm << /Fields [5 0 R] /NeedAppearances false >> >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 100 100] /CropBox [10 10 90 90] /Resources << >> /Contents 4 0 R /Annots [5 0 R] >>",
                "<< /Length 0 >>\nstream\nendstream",
                "<< /Type /Annot /Subtype /Widget /FT /Tx /T (fixture) /V (value) /Rect [20 20 30 30] /F 4 /P 3 0 R /AP << /N 6 0 R >> >>",
                FormattableString.Invariant(
                    $"<< /Type /XObject /Subtype /Form /BBox [0 0 10 10] /Resources << >> /Length {Appearance.Length} >>\nstream\n{Appearance}endstream"
                ),
            ]
        );
        if (restricted)
        {
            input = RestrictedPdf(input, "restricted-widget");
        }
        string output = Path.Combine(_root, "widget-overlay");

        await ImageCommands.OverlayAsync(input, input, output, 72, null, CancellationToken.None);

        using SKBitmap black = SKBitmap.Decode(Path.Combine(output, "page1-a-reference-black.png"));
        Assert.Equal(100, black.Width);
        Assert.Equal(100, black.Height);
        Assert.Equal(new SKColor(76, 76, 76), black.GetPixel(25, 75));
        byte[] bytes = File.ReadAllBytes(input);
        var result = PageComparison.CompareDocuments(bytes, bytes, _root, "widgets", true);
        using var widget = SKBitmap.Decode(Path.Combine(_root, result.Pages[0].ReferenceImage!));
        Assert.Equal(new SKColor(76, 76, 76), widget.GetPixel(25, 75));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task Overlay_SupportedOptionalContent_PreservesHiddenLayer(bool restricted, bool cropped)
    {
        string input = LayerPdf("supported-layers", cropped);
        if (restricted)
        {
            input = RestrictedPdf(input, "restricted-uncropped-layers");
        }
        string output = Path.Combine(_root, "supported-layers-overlay");

        await ImageCommands.OverlayAsync(input, input, output, 72, null, CancellationToken.None);

        using SKBitmap black = SKBitmap.Decode(Path.Combine(output, "page1-a-reference-black.png"));
        Assert.Equal(200, black.Width);
        Assert.Equal(100, black.Height);
        Assert.Equal(SKColors.White, black.GetPixel(65, 65));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HiddenLayerStaysHiddenInPageComparisons(bool cropped)
    {
        string hidden = LayerPdf("hidden", cropped);
        string blank = RawPdf(
            "blank",
            [
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] /Resources << >> /Contents 4 0 R >>",
                "<< /Length 0 >>\nstream\nendstream",
            ]
        );
        string output = Path.Combine(_root, "pages");
        Assert.Equal(0, await FidelityCli.RunAsync(["pages", hidden, blank, output]));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "pages.json")));
        Assert.Equal("passed", json.RootElement.GetProperty("status").GetString());
        var split = PageComparison.Split(File.ReadAllBytes(hidden));
        var empty = PageComparison.Split(File.ReadAllBytes(blank));
        Assert.Equal("passed", PageComparison.ComparePages(split, empty, _root, "split", true).Status);
    }

    [Fact]
    public async Task ReportKeepsSmallDifferencesAfterRebuild()
    {
        string Input(string name, string extra)
        {
            string marks = "0 0 510 700 re f " + extra + "\n";
            return RawPdf(
                name,
                [
                    "<< /Type /Catalog /Pages 2 0 R >>",
                    "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                    "<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << >> /Contents 4 0 R >>",
                    FormattableString.Invariant($"<< /Length {marks.Length} >>\nstream\n{marks}endstream"),
                ]
            );
        }

        var pair = new PdfPair("mark", Input("before", ""), Input("after", "530 2 5 5 re f"));
        double ink = pair.Compare().Ink;
        Assert.InRange(ink, 99.99, 99.9999);
        string output = Path.Combine(_root, "report");
        await FidelityReport.CreateAsync([pair], output);
        Check();
        await FidelityReport.RebuildAsync(output);
        Check();

        void Check()
        {
            string html = File.ReadAllText(Path.Combine(output, "fidelity.html"));
            string payload = html.Split("type=\"application/json\">")[1].Split("</script>")[0];
            using var json = JsonDocument.Parse(payload);
            Assert.Equal(ink, json.RootElement.GetProperty("samples")[0].GetProperty("ink").GetDouble());
        }
    }

    [Fact]
    public async Task PagesContinueAfterInvalidMiddlePage()
    {
        string input = RawPdf(
            "invalid-rotation",
            [
                "<< /Type /Catalog /Pages 2 0 R >>",
                "<< /Type /Pages /Kids [3 0 R 4 0 R 5 0 R] /Count 3 /MediaBox [0 0 200 100] /Resources << >> >>",
                "<< /Type /Page /Parent 2 0 R >>",
                "<< /Type /Page /Parent 2 0 R /Rotate 45 >>",
                "<< /Type /Page /Parent 2 0 R >>",
            ]
        );
        string output = Path.Combine(_root, "results");
        Assert.Equal(1, await FidelityCli.RunAsync(["pages", input, input, output]));
        using var json = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(output, "pages.json")));
        var pages = json.RootElement.GetProperty("pages");
        Assert.Equal("passed", pages[0].GetProperty("status").GetString());
        Assert.StartsWith("comparison-error:", pages[1].GetProperty("status").GetString());
        Assert.Equal("passed", pages[2].GetProperty("status").GetString());
    }

    private string LayerPdf(string name, bool cropped)
    {
        const string Content = "/OC /HiddenLayer BDC 0 0 0 rg 60 30 10 10 re f EMC\n";
        return RawPdf(
            name,
            [
                "<< /Type /Catalog /Pages 2 0 R /OCProperties << /OCGs [5 0 R] /D << /BaseState /ON /OFF [5 0 R] >> >> >>",
                "<< /Type /Pages /Kids [3 0 R] /Count 1 >>",
                $"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 200 100] {(cropped ? "/CropBox [50 20 150 80]" : "")} /Resources << /Properties << /HiddenLayer 5 0 R >> >> /Contents 4 0 R >>",
                FormattableString.Invariant($"<< /Length {Content.Length} >>\nstream\n{Content}endstream"),
                "<< /Type /OCG /Name (fixture-hidden-layer) >>",
            ]
        );
    }

    private string RestrictedPdf(string source, string name)
    {
        using PdfSharp.Pdf.PdfDocument document = PdfReader.Open(source, PdfDocumentOpenMode.Modify);
        document.SecuritySettings.OwnerPassword = Guid.NewGuid().ToString("N");
        document.SecuritySettings.PermitModifyDocument = false;
        string path = Path.Combine(_root, name + ".pdf");
        document.Save(path);
        return path;
    }

    private string CroppedPdf(string name, bool cropped, bool inherited, int originX, int originY, int rotation = 0)
    {
        string boxes = FormattableString.Invariant($"/MediaBox [{originX} {originY} {originX + 200} {originY + 100}]");
        if (cropped)
        {
            boxes += FormattableString.Invariant(
                $" /CropBox [{originX + 50} {originY + 20} {originX + 150} {originY + 80}]"
            );
        }
        string content = FormattableString.Invariant(
            $"0 0 0 rg {originX + 10} {originY + 10} 10 10 re f {originX + 60} {originY + 30} 10 10 re f {originX + 180} {originY + 85} 10 10 re f\nBT /F1 12 Tf {originX + 60} {originY + 60} Td (anchor) Tj ET\nBT /F1 12 Tf {originX + 10} {originY + 15} Td (outside) Tj ET\n"
        );
        return RawPdf(
            name,
            [
                "<< /Type /Catalog /Pages 2 0 R >>",
                $"<< /Type /Pages /Kids [3 0 R] /Count 1 {(inherited ? boxes : "")} >>",
                FormattableString.Invariant(
                    $"<< /Type /Page /Parent 2 0 R {(inherited ? "" : boxes)} /Rotate {rotation} /Resources << /Font << /F1 5 0 R >> >> /Contents 4 0 R >>"
                ),
                FormattableString.Invariant($"<< /Length {content.Length} >>\nstream\n{content}endstream"),
                "<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica >>",
            ]
        );
    }

    private string RawPdf(string name, string[] objects)
    {
        var pdf = new StringBuilder("%PDF-1.4\n");
        var offsets = new List<int>();
        for (int index = 0; index < objects.Length; index++)
        {
            offsets.Add(pdf.Length);
            pdf.Append(CultureInfo.InvariantCulture, $"{index + 1} 0 obj\n{objects[index]}\nendobj\n");
        }
        int xref = pdf.Length;
        pdf.Append(CultureInfo.InvariantCulture, $"xref\n0 {objects.Length + 1}\n0000000000 65535 f \n");
        foreach (int offset in offsets)
        {
            pdf.Append(CultureInfo.InvariantCulture, $"{offset:D10} 00000 n \n");
        }
        pdf.Append(
            CultureInfo.InvariantCulture,
            $"trailer\n<< /Size {objects.Length + 1} /Root 1 0 R >>\nstartxref\n{xref}\n%%EOF\n"
        );
        string input = Path.Combine(_root, name + ".pdf");
        File.WriteAllText(input, pdf.ToString(), Encoding.ASCII);
        return input;
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
