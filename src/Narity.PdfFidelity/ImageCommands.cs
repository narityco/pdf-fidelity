using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using PDFtoImage;
using SkiaSharp;

namespace Narity.PdfFidelity;

public static class ImageCommands
{
    private static readonly (string Name, string Suffix)[] Views =
    [
        ("c-overlay", ""),
        ("a-reference-black", "-ref"),
        ("b-candidate-blue", "-ours"),
    ];

    public static void ResizeJpeg(string source, string destination, int width, int quality)
    {
        using SKBitmap input = SKBitmap.Decode(source)
            ?? throw new InvalidDataException("Cannot decode the source image.");
        ResizeJpeg(input, destination, width, quality);
    }

    private static void ResizeJpeg(SKBitmap input, string destination, int width, int quality)
    {
        int height = checked((int)((long)input.Height * width / input.Width));
        using SKBitmap resized = ResizeBitmap(input, width, height, opaque: true);
        Save(resized, destination, SKEncodedImageFormat.Jpeg, quality);
    }

    public static void CreateImages(string work, IEnumerable<string>? ids) => CreateImages(work, ids, default);

    public static void CreateImages(string work, IEnumerable<string>? ids, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string target = Path.Combine(work, ids is null ? "corpusweb" : "web");
        Directory.CreateDirectory(target);
        if (ids is null)
        {
            foreach (string line in File.ReadLines(Path.Combine(work, "corpus-index.tsv")))
            {
                string[] fields = line.Split('\t');
                FidelityCommands.ValidateIndexRow(fields);
                if (fields[3] != "OK")
                {
                    continue;
                }

                foreach (var view in Views)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string source = Path.Combine(work, "corpus", fields[2] + ".d", "page1-" + view.Name + ".png");
                    if (!File.Exists(source))
                    {
                        continue;
                    }

                    string output = Path.Combine(target, fields[2] + view.Suffix + ".jpg");
                    ResizeJpeg(source, output, 560, 45);
                }
            }
        }
        else
        {
            foreach (string id in ids)
            {
                PdfPair.ValidateId(id);
                foreach (var view in Views)
                {
                    foreach (
                        string source in Directory
                            .GetFiles(Path.Combine(work, "diff-" + id), "page*-" + view.Name + ".png")
                            .Order(StringComparer.Ordinal)
                    )
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        string page = Path.GetFileName(source).Split('-')[0];
                        string output = Path.Combine(target, id + "-" + page + view.Suffix + ".jpg");
                        ResizeJpeg(source, output, 1000, 70);
                    }
                }
            }
        }
        PrintSummary(target, ids is null);
    }

    internal static void PrintSummary(string target, bool corpus)
    {
        var images = new DirectoryInfo(target).GetFiles("*.jpg");
        long total = images.Sum(image => image.Length);
        Console.WriteLine(
            FormattableString.Invariant($"  {images.Length}{(corpus ? " corpus" : "")} images, {total / 1e6:F1} MB")
        );
    }

    public static Task OverlayAsync(
        string reference,
        string candidate,
        string output,
        int dpi,
        int? pages,
        CancellationToken cancellationToken
    ) => OverlayAsync(reference, candidate, output, dpi, pages, cancellationToken, null);

    [SuppressMessage(
        "Interoperability",
        "CA1416",
        Justification = "The runtime guard limits PDFtoImage calls to supported macOS, Linux, and Windows hosts."
    )]
    internal static async Task OverlayAsync(
        string reference,
        string candidate,
        string output,
        int dpi,
        int? pages,
        CancellationToken cancellationToken,
        string? previewPrefix
    )
    {
        if (dpi <= 0 || pages is <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(dpi), "DPI and page count must be positive.");
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (!(OperatingSystem.IsMacOS() || OperatingSystem.IsLinux() || OperatingSystem.IsWindows()))
        {
            throw new PlatformNotSupportedException("PDF rasterization requires macOS, Linux, or Windows.");
        }
        if (Directory.Exists(output) && Directory.EnumerateFileSystemEntries(output).Any())
        {
            throw new IOException("Use an empty output directory to avoid mixing comparisons.");
        }
        using Stream referenceStream = PdfInput.OpenForMeasurement(reference, pages, cancellationToken);
        using Stream candidateStream = PdfInput.OpenForMeasurement(candidate, pages, cancellationToken);
        int shared = Math.Min(
            Conversion.GetPageCount(referenceStream, leaveOpen: true),
            Conversion.GetPageCount(candidateStream, leaveOpen: true)
        );
        int count = Math.Min(shared, pages ?? shared);
        referenceStream.Position = 0;
        candidateStream.Position = 0;
        var options = new RenderOptions(Dpi: dpi, WithAnnotations: true, WithFormFill: true);
        IAsyncEnumerator<SKBitmap> references = Conversion
            .ToImagesAsync(
                referenceStream,
                Enumerable.Range(0, count),
                leaveOpen: true,
                options: options,
                cancellationToken: cancellationToken
            )
            .GetAsyncEnumerator(cancellationToken);
        await using (references.ConfigureAwait(false))
        {
            IAsyncEnumerator<SKBitmap> candidates = Conversion
                .ToImagesAsync(
                    candidateStream,
                    Enumerable.Range(0, count),
                    leaveOpen: true,
                    options: options,
                    cancellationToken: cancellationToken
                )
                .GetAsyncEnumerator(cancellationToken);
            await using (candidates.ConfigureAwait(false))
            {
                Directory.CreateDirectory(output);
                for (int index = 0; index < count; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!await references.MoveNextAsync().ConfigureAwait(false))
                    {
                        throw new InvalidDataException("Missing reference PDF page.");
                    }
                    using SKBitmap a = references.Current;
                    if (!await candidates.MoveNextAsync().ConfigureAwait(false))
                    {
                        throw new InvalidDataException("Missing candidate PDF page.");
                    }
                    using SKBitmap b = candidates.Current;
                    WriteOverlayPage(a, b, output, index, cancellationToken, previewPrefix);
                }
            }
        }
    }

    // Keep pixel buffers scoped to one synchronous page write.
    private static void WriteOverlayPage(
        SKBitmap a,
        SKBitmap b,
        string output,
        int index,
        CancellationToken cancellationToken,
        string? previewPrefix
    )
    {
        int aWidth = a.Width,
            aHeight = a.Height;
        int bWidth = b.Width,
            bHeight = b.Height;
        int width = Math.Max(aWidth, bWidth),
            height = Math.Max(aHeight, bHeight);
        SKColor[] aa = a.Pixels,
            bb = b.Pixels;
        // Both input arrays are copies. Reuse each one when padding is unnecessary.
        int count = checked(width * height);
        var black = aa.Length == count ? aa : new SKColor[count];
        var blue = bb.Length == count ? bb : new SKColor[count];
        var overlay = new SKColor[count];
        for (int y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (int x = 0; x < width; x++)
            {
                int value = x + y * width;
                int referenceGray = x < aWidth && y < aHeight ? Gray(aa[x + y * aWidth]) : 255;
                int candidateGray = x < bWidth && y < bHeight ? Gray(bb[x + y * bWidth]) : 255;
                black[value] = new SKColor((byte)referenceGray, (byte)referenceGray, (byte)referenceGray);
                blue[value] = new SKColor((byte)candidateGray, (byte)candidateGray, 255);
                int alpha = (255 - candidateGray) / 2;
                byte red = (byte)((referenceGray * (255 - alpha) + 127) / 255);
                byte mixBlue = (byte)((referenceGray * (255 - alpha) + 255 * alpha + 127) / 255);
                overlay[value] = new SKColor(red, red, mixBlue);
            }
        }

        string page = "page" + (index + 1).ToString(CultureInfo.InvariantCulture);
        foreach (var (name, suffix) in Views)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var bitmap = new SKBitmap(width, height, SKColorType.Rgba8888, SKAlphaType.Opaque);
            bitmap.Pixels = name switch
            {
                "a-reference-black" => black,
                "b-candidate-blue" => blue,
                _ => overlay,
            };
            Save(bitmap, Path.Combine(output, page + "-" + name + ".png"), SKEncodedImageFormat.Png, 100);
            if (previewPrefix is not null)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ResizeJpeg(bitmap, previewPrefix + "-" + page + suffix + ".jpg", 1000, 70);
            }
        }
        Console.WriteLine(
            FormattableString.Invariant($"page {index + 1}: {width}x{height} -> page{index + 1}-c-overlay.png")
        );
    }

    public static SKBitmap ResizeBitmap(SKBitmap source, int width, int height, bool opaque)
    {
        var destination = new SKBitmap(
            width,
            height,
            SKColorType.Rgba8888,
            opaque ? SKAlphaType.Opaque : SKAlphaType.Premul
        );
        try
        {
            using var canvas = new SKCanvas(destination);
            canvas.Clear(opaque ? SKColors.White : SKColors.Transparent);
            using SKImage image = SKImage.FromBitmap(source);
            canvas.DrawImage(
                image,
                new SKRect(0, 0, width, height),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear)
            );
            canvas.Flush();
            return destination;
        }
        catch
        {
            destination.Dispose();
            throw;
        }
    }

    private static int Gray(SKColor value) =>
        (value.Red * 19595 + value.Green * 38470 + value.Blue * 7471 + 32768) >> 16;

    private static void Save(SKBitmap bitmap, string path, SKEncodedImageFormat format, int quality)
    {
        using SKImage image = SKImage.FromBitmap(bitmap);
        using SKData encoded = image.Encode(format, quality);
        using FileStream destination = File.Open(
            path,
            format == SKEncodedImageFormat.Png ? FileMode.CreateNew : FileMode.Create,
            FileAccess.Write
        );
        encoded.SaveTo(destination);
    }
}
