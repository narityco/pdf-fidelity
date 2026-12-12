using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Narity.PdfFidelity;

[System.ComponentModel.Localizable(false)]
public static class FidelityCommands
{
    // Keep only paths in memory. Serialize each JPEG when the report stream reaches it.
    [JsonConverter(typeof(PreviewConverter))]
    private readonly record struct Preview(string Path);

    private sealed class PreviewConverter : JsonConverter<Preview>
    {
        public override Preview Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, Preview preview, JsonSerializerOptions options)
        {
            string uri = "data:image/jpeg;base64," + Convert.ToBase64String(File.ReadAllBytes(preview.Path));
            // Base64 contains no HTML delimiters. Avoid expanding each plus sign to a Unicode escape.
            writer.WriteStringValue(
                JsonEncodedText.Encode(uri, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
            );
        }
    }

    public static string MetricRow(PdfPair pair, Comparison comparison)
    {
        PdfPair.ValidateId(pair.Id);
        // Preserve the familiar fixed decimals where they represent the exact value.
        static string Number(double value, int digits) =>
            value.ToString(
                Math.Round(value, digits) == value ? (digits == 1 ? "F1" : "F2") : "R",
                CultureInfo.InvariantCulture
            );

        string drift = comparison.Drift is double distance ? Number(distance, 2) : "none";
        return string.Create(
            CultureInfo.InvariantCulture,
            $"METRIC\t{pair.Id}\t{comparison.ReferencePages}\t{comparison.CandidatePages}\t{Number(comparison.Text, 1)}\t{drift}\t{Number(comparison.Ink, 1)}"
        );
    }

    public static IReadOnlyDictionary<string, JsonObject> ReadMetrics(string work)
    {
        var metrics = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (string line in File.ReadLines(Path.Combine(work, "metrics.tsv")))
        {
            string[] fields = line.Split('\t');
            if (fields.Length != 7 || fields[0] != "METRIC")
            {
                throw new InvalidDataException("Expected seven fields in each METRIC row.");
            }
            PdfPair.ValidateId(fields[1]);
            if (metrics.ContainsKey(fields[1]))
            {
                throw new InvalidDataException("Duplicate report metrics.");
            }
            metrics[fields[1]] = new JsonObject
            {
                ["cpages"] = Integer(fields[2]),
                ["rpages"] = Integer(fields[3]),
                ["text"] = Number(fields[4]),
                ["drift"] = fields[5] == "none" ? null : Number(fields[5]),
                ["ink"] = Number(fields[6]),
            };
        }
        return metrics;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Globalization",
        "CA1303:Do not pass literals as localized parameters",
        Justification = "The command-line interface uses stable English diagnostics for automation."
    )]
    public static async Task BuildAsync(
        string work,
        IReadOnlyList<PdfPair> reports,
        (JsonArray Rows, JsonObject Summary)? corpus,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        PdfPair.Validate(reports);
        var metrics = ReadMetrics(work);
        var (rows, summary) = corpus ?? (new JsonArray(), new JsonObject());
        var samples = new JsonArray();
        var plates = new Dictionary<string, Preview>(StringComparer.Ordinal);
        (string Suffix, string Key)[] views = [("", "overlay"), ("-ref", "reference"), ("-ours", "candidate")];
        foreach (PdfPair report in reports)
        {
            string id = report.Id;
            int pages = Directory.GetFiles(Path.Combine(work, "diff-" + id), "page*-c-overlay.png").Length;
            if (pages == 0)
            {
                throw new InvalidDataException("Missing overlay pages for report " + id + ".");
            }
            if (!metrics.TryGetValue(id, out JsonObject? reportMetrics))
            {
                throw new InvalidDataException("Missing metrics for report " + id + ".");
            }
            if (pages != Math.Min(reportMetrics["cpages"]!.GetValue<int>(), reportMetrics["rpages"]!.GetValue<int>()))
            {
                throw new InvalidDataException("Overlay page count differs from shared pages for " + id + ".");
            }
            var sample = new JsonObject
            {
                ["id"] = id,
                ["short"] = report.Short ?? id,
                ["orient"] = report.Orient ?? "",
                ["note"] = report.Note ?? "",
            };
            foreach (var metric in reportMetrics)
            {
                sample[metric.Key] = metric.Value?.DeepClone();
            }

            sample["pages"] = pages;
            sample["ref"] = Path.GetFileName(report.Reference);
            sample["name"] = Path.GetFileName(report.Candidate);
            samples.Add(sample);
            for (int page = 1; page <= pages; page++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var view in views)
                {
                    plates[FormattableString.Invariant($"{id}-{page}-{view.Key}")] = new Preview(
                        Path.Combine(work, "web", FormattableString.Invariant($"{id}-page{page}{view.Suffix}.jpg"))
                    );
                }
            }
        }
        var gallery = new JsonArray();
        var shots = new Dictionary<string, Preview>(StringComparer.Ordinal);
        string index = Path.Combine(work, "corpus-index.tsv");
        if (corpus is not null && File.Exists(index))
        {
            foreach (string line in await File.ReadAllLinesAsync(index, cancellationToken).ConfigureAwait(false))
            {
                string[] fields = line.Split('\t');
                ValidateIndexRow(fields);
                if (fields[3] != "OK" || !File.Exists(Path.Combine(work, "corpusweb", fields[2] + ".jpg")))
                {
                    continue;
                }

                JsonObject? measured = rows.OfType<JsonObject>()
                    .FirstOrDefault(row => Text(row, "c") == fields[0] && Text(row, "p") == fields[1]);
                var entry = new JsonObject
                {
                    ["c"] = fields[0],
                    ["p"] = fields[1],
                    ["s"] = fields[2],
                };
                foreach (string key in new[] { "t", "d", "i", "cp", "rp" })
                {
                    entry[key] = measured?[key]?.DeepClone();
                }

                gallery.Add(entry);
                cancellationToken.ThrowIfCancellationRequested();
                foreach (var view in views)
                {
                    string path = Path.Combine(work, "corpusweb", fields[2] + view.Suffix + ".jpg");
                    if (File.Exists(path))
                    {
                        shots[fields[2] + "-" + view.Key] = new Preview(path);
                    }
                }
            }
            Console.WriteLine(
                FormattableString.Invariant($"  corpus gallery: {gallery.Count} reports, {shots.Count} images")
            );
        }
        string findingsPath = Path.Combine(work, "findings.json");
        JsonNode findings = File.Exists(findingsPath)
            ? JsonNode.Parse(await File.ReadAllTextAsync(findingsPath, cancellationToken).ConfigureAwait(false))
                ?? new JsonArray()
            : new JsonArray();
        if (findings.AsArray().Count == 0)
        {
            Console.WriteLine("  note: no findings.json — the page ships without the findings section");
        }

        cancellationToken.ThrowIfCancellationRequested();
        var payload = new
        {
            plates,
            rows,
            samples,
            summary,
            findings,
            meta = new { built = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) },
            gallery,
            shots,
        };
        string output = Path.Combine(work, "fidelity.html");
        using Stream templateStream = typeof(FidelityCommands).Assembly.GetManifestResourceStream(
            "Narity.PdfFidelity.template.html"
        ) ?? throw new InvalidDataException("Missing HTML template.");
        using var templateReader = new StreamReader(templateStream);
        string template = await templateReader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        string[] parts = template.Split("__PAYLOAD__", 2, StringSplitOptions.None);
        string temporary = Path.Combine(work, Path.GetRandomFileName());
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write);
        try
        {
            await using (stream.ConfigureAwait(false))
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes(parts[0]), cancellationToken).ConfigureAwait(false);
                await JsonSerializer
                    .SerializeAsync(stream, payload, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(parts[1]), cancellationToken).ConfigureAwait(false);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, output, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
        long bytes = new FileInfo(output).Length;
        Console.WriteLine(FormattableString.Invariant($"  {output}  {bytes / 1e6:F1} MB"));
        if (bytes > 15_000_000)
        {
            Console.WriteLine("  The report exceeds 15 MB. Consider comparing fewer pairs at a time.");
        }
    }

    public static void ValidateIndexRow(string[] fields)
    {
        if (fields.Length != 4)
        {
            throw new InvalidDataException("Expected four fields in each corpus index row.");
        }
        PdfPair.ValidateId(fields[2]);
    }

    private static int Integer(string value) => int.Parse(value, CultureInfo.InvariantCulture);

    private static double Number(string value) => double.Parse(value, CultureInfo.InvariantCulture);

    private static string Text(JsonObject row, string key) => row[key]?.GetValue<string>() ?? "";
}
