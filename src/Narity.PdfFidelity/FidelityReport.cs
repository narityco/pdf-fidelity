using System.Text.Json;

namespace Narity.PdfFidelity;

public static class FidelityReport
{
    /// <summary>Compare PDF pairs and write scores, overlays, diagnostics and an offline HTML report.</summary>
    public static async Task CreateAsync(
        IReadOnlyList<PdfPair> pairs,
        string output,
        CancellationToken cancellationToken = default
    )
    {
        PdfPair.Validate(pairs);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(output);
        if (Directory.EnumerateFileSystemEntries(output).Any())
        {
            throw new IOException("Use an empty output directory to avoid mixing comparisons.");
        }

        string previews = Directory.CreateDirectory(Path.Combine(output, "web")).FullName;
        var rows = new List<string>();
        foreach (PdfPair pair in pairs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string metric = FidelityCommands.MetricRow(pair, pair.Compare(cancellationToken));
            await ImageCommands
                .OverlayAsync(
                    pair.Reference,
                    pair.Candidate,
                    Path.Combine(output, "diff-" + pair.Id),
                    150,
                    null,
                    cancellationToken,
                    Path.Combine(previews, pair.Id)
                )
                .ConfigureAwait(false);
            rows.Add(metric);
        }

        PdfTextCommands.WriteBatch(pairs, Path.Combine(output, "diagnostics"), cancellationToken);
        ImageCommands.PrintSummary(previews, corpus: false);
        await File.WriteAllTextAsync(
                Path.Combine(output, "pairs.json"),
                JsonSerializer.Serialize(
                    pairs.Select(pair =>
                        pair with
                        {
                            Reference = Path.GetFileName(pair.Reference),
                            Candidate = Path.GetFileName(pair.Candidate),
                        }
                    ),
                    JsonSerializerOptions.Web
                ),
                cancellationToken
            )
            .ConfigureAwait(false);
        await File.WriteAllLinesAsync(Path.Combine(output, "metrics.tsv"), rows, cancellationToken)
            .ConfigureAwait(false);
        await RebuildAsync(output, cancellationToken).ConfigureAwait(false);
        foreach (string row in rows)
        {
            Console.WriteLine(row);
        }
    }

    /// <summary>Rebuild the report after editing findings.json. The original PDFs are not needed.</summary>
    public static Task RebuildAsync(string output, CancellationToken cancellationToken = default) =>
        FidelityCommands.BuildAsync(output, PdfPair.Read(Path.Combine(output, "pairs.json")), null, cancellationToken);
}
