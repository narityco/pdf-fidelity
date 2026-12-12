using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace Narity.PdfFidelity;

public static class PdfInput
{
    public static Stream OpenMediaBox(string path, int? pages, CancellationToken cancellationToken) =>
        (Stream?)Normalize(() => File.OpenRead(path), pages, cancellationToken) ?? File.OpenRead(path);

    internal static Stream OpenForMeasurement(string path, int? pages, CancellationToken cancellationToken) =>
        (Stream?)Normalize(() => File.OpenRead(path), pages, cancellationToken, RejectScale) ?? File.OpenRead(path);

    internal static void RejectScale(int index) =>
        throw new NotSupportedException($"Page {index + 1} has an unsupported /UserUnit. Use a PDF with /UserUnit 1.");

    internal static byte[] MediaBox(
        byte[] pdf,
        int? pages,
        CancellationToken cancellationToken = default,
        Action<int>? unsupportedScale = null
    )
    {
        using var normalized = Normalize(
            () => new MemoryStream(pdf),
            pages,
            cancellationToken,
            unsupportedScale ?? RejectScale
        );
        return normalized?.ToArray() ?? pdf;
    }

    private static MemoryStream? Normalize(
        Func<Stream> open,
        int? pages,
        CancellationToken cancellationToken,
        Action<int>? unsupportedScale = null
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var input = open();
        using (PdfDocument document = PdfReader.Open(input, PdfDocumentOpenMode.Import))
        {
            int requested = Math.Min(document.PageCount, pages ?? document.PageCount);
            bool cropped = false;
            for (int index = 0; index < requested; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                PdfPage page = document.Pages[index];
                if (page.Elements.ContainsKey("/UserUnit") && page.Elements.GetReal("/UserUnit") != 1)
                {
                    unsupportedScale?.Invoke(index);
                }
                PdfRectangle crop = page.CropBoxReadOnly;
                cropped |= !crop.IsZero && crop != page.MediaBox;
            }
            if (cropped)
            {
                using var original = open();
                PdfDocument copy;
                bool restricted = false;
                try
                {
                    copy = PdfReader.Open(original, PdfDocumentOpenMode.Modify);
                }
                catch (PdfReaderException error)
                {
                    // Import proved readability; owner restrictions can still reject Modify.
                    if (document.Internals.Catalog.Elements.ContainsKey("/OCProperties"))
                    {
                        throw new NotSupportedException(
                            "Cropped PDFs with editing restrictions and optional-content layers are not supported. Use an unrestricted PDF.",
                            error
                        );
                    }
                    copy = new PdfDocument();
                    restricted = true;
                }
                using (copy)
                {
                    for (int index = 0; index < document.PageCount; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        PdfPage source = document.Pages[index];
                        PdfPage page = restricted ? copy.AddPage(source) : copy.Pages[index];
                        if (restricted && source.Elements.ContainsKey("/UserUnit"))
                        {
                            page.Elements.SetReal("/UserUnit", source.Elements.GetReal("/UserUnit"));
                        }
                        if (index < requested)
                        {
                            // Preserve the media-box coordinates used by the replaced Poppler commands.
                            page.CropBox = page.MediaBox;
                        }
                    }
                    var normalized = new MemoryStream();
                    try
                    {
                        copy.Save(normalized, closeStream: false);
                        normalized.Position = 0;
                        return normalized;
                    }
                    catch
                    {
                        normalized.Dispose();
                        throw;
                    }
                }
            }
        }
        return null;
    }
}
