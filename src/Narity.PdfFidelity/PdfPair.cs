using System.Text.Json;

namespace Narity.PdfFidelity;

public sealed record PdfPair(
    string Id,
    string Reference,
    string Candidate,
    string? Short = null,
    string? Orient = null,
    string? Note = null
)
{
    public static IReadOnlyList<PdfPair> Read(string manifest)
    {
        string directory = Path.GetDirectoryName(Path.GetFullPath(manifest))!;
        var pairs = JsonSerializer.Deserialize<PdfPair[]>(File.ReadAllText(manifest), JsonSerializerOptions.Web)
            ?? throw new InvalidDataException("Expected an array of PDF pairs.");
        Validate(pairs);
        return pairs
            .Select(pair =>
                pair with
                {
                    Reference = Path.GetFullPath(pair.Reference, directory),
                    Candidate = Path.GetFullPath(pair.Candidate, directory),
                }
            )
            .ToArray();
    }

    public static void Validate(IReadOnlyList<PdfPair> pairs)
    {
        if (pairs.Count == 0)
        {
            throw new InvalidDataException("Supply at least one pair of PDFs.");
        }
        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var pair in pairs)
        {
            if (pair is null || string.IsNullOrWhiteSpace(pair.Reference) || string.IsNullOrWhiteSpace(pair.Candidate))
            {
                throw new InvalidDataException("Each pair requires reference and candidate files.");
            }
            ValidateId(pair.Id);
            if (!ids.Add(pair.Id))
            {
                throw new InvalidDataException("Duplicate pair ID: " + pair.Id);
            }
        }
    }

    public static void ValidateId(string id)
    {
        if (
            string.IsNullOrEmpty(id)
            || !char.IsAsciiLetterOrDigit(id[0])
            || id.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not '-' and not '_')
        )
        {
            throw new InvalidDataException(
                "IDs must contain ASCII letters, digits, hyphens, or underscores and start with a letter or digit."
            );
        }
    }

    public Comparison Compare() => Compare(default);

    public Comparison Compare(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] reference = File.ReadAllBytes(Reference);
        cancellationToken.ThrowIfCancellationRequested();
        return PdfComparison.Compare(reference, File.ReadAllBytes(Candidate), cancellationToken);
    }
}
