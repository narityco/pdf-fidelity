using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Narity.PdfFidelity;

public static class FidelityCli
{
    /// <summary>Run the command-line interface, returning its process exit code.</summary>
    public static async Task<int> RunAsync(string[] args)
    {
        const string Help = """
            pdf-fidelity score <reference.pdf> <candidate.pdf>
            pdf-fidelity compare <reference.pdf> <candidate.pdf> <output>
            pdf-fidelity pages <reference.pdf> <candidate.pdf> <output> [--relaxed]
            pdf-fidelity batch <pairs.json> <output>
            pdf-fidelity build <output>
            pdf-fidelity overlay <reference.pdf> <candidate.pdf> <output> [dpi] [pages]
            pdf-fidelity text <file.pdf> [--page <number>] [--format text|json]

            Score writes JSON. Compare and batch create an offline report in an empty directory.
            Build refreshes that report after edits to findings.json.
            """;

        if (args is [] or ["--help"] or ["-h"])
        {
            Console.WriteLine(Help);
            return 0;
        }
        Console.OutputEncoding = new UTF8Encoding(false);
        using var cancellation = new CancellationTokenSource();
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            cancellation.Cancel();
        }
        using var termination = OperatingSystem.IsWindows()
            ? null
            : PosixSignalRegistration.Create(PosixSignal.SIGTERM, ctx =>
            {
                ctx.Cancel = true;
                cancellation.Cancel();
            });
        CancellationToken token = cancellation.Token;
        Console.CancelKeyPress += Cancel;
        try
        {
            switch (args)
            {
                case ["score", var reference, var candidate]:
                    Comparison result = new PdfPair("pair", reference, candidate).Compare(token);
                    Console.WriteLine(JsonSerializer.Serialize(result, JsonSerializerOptions.Web));
                    break;
                case ["pages", var reference, var candidate, var output, .. var flags] when flags is [] or ["--relaxed"]:
                    Directory.CreateDirectory(output);
                    if (Directory.EnumerateFileSystemEntries(output).Any())
                    {
                        throw new IOException("Use an empty output directory to avoid mixing comparisons.");
                    }
                    var resultByPage = PageComparison.CompareDocuments(
                        await File.ReadAllBytesAsync(reference, token),
                        await File.ReadAllBytesAsync(candidate, token),
                        output,
                        "images",
                        flags.Length == 0,
                        token
                    );
                    string json = JsonSerializer.Serialize(resultByPage, JsonSerializerOptions.Web);
                    await File.WriteAllTextAsync(Path.Combine(output, "pages.json"), json, token);
                    Console.WriteLine(json);
                    return resultByPage.Pages.Any(page =>
                        page.Status.StartsWith("comparison-error:", StringComparison.Ordinal)
                    )
                        ? 1
                        : 0;
                case ["compare", var reference, var candidate, var output]:
                    await FidelityReport.CreateAsync(
                        [new PdfPair("pair", reference, candidate, Path.GetFileName(candidate))],
                        output,
                        token
                    );
                    break;
                case ["batch", var manifest, var output]:
                    await FidelityReport.CreateAsync(PdfPair.Read(manifest), output, token);
                    break;
                case ["build", var output]:
                    await FidelityReport.RebuildAsync(output, token);
                    break;
                case ["text", _, ..]:
                    Console.Write(PdfTextCommands.Extract(args[1..], token));
                    break;
                case ["overlay", var reference, var candidate, var output, .. var options] when options.Length <= 2:
                    await ImageCommands.OverlayAsync(
                        reference,
                        candidate,
                        output,
                        options.Length >= 1 ? int.Parse(options[0], CultureInfo.InvariantCulture) : 150,
                        options.Length == 2 ? int.Parse(options[1], CultureInfo.InvariantCulture) : null,
                        token
                    );
                    break;
                default:
                    Console.Error.WriteLine(Help);
                    return 2;
            }
            return 0;
        }
        catch (OperationCanceledException)
        {
            return 130;
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error.Message);
            return 1;
        }
        finally
        {
            Console.CancelKeyPress -= Cancel;
        }
    }
}
