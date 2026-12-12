# PDF Fidelity

Compare two PDFs locally. Inspect text changes, measure position drift in points and see where ink differs.
The offline HTML report lets you switch between the reference, candidate and overlay on each shared page.

Use the [.NET library](https://www.nuget.org/packages/Narity.PdfFidelity), the CLI or the [agent skill](skills/pdf-fidelity/SKILL.md).
All three use the same comparison code. No PDF service, account or external PDF utility is required.

## Compare two files

Install the .NET 10 SDK on Linux, macOS or Windows. On Debian or Ubuntu, install `libfontconfig1`.
The first run restores dependencies from NuGet.org.

```sh
git clone https://github.com/narityco/pdf-fidelity.git
cd pdf-fidelity
dotnet run --project src/PdfFidelity.Cli -- compare reference.pdf candidate.pdf result
```

Open `result/fidelity.html` in a browser. Use an empty output directory for each comparison.
Click a page to zoom. The reference is black and the candidate is blue. Offset marks show movement.
Check both page counts first. Extra pages have no partner and receive no overlay.

To install the agent skill, copy the complete `skills/pdf-fidelity` directory to your agent's skills directory.
For Codex, use `~/.agents/skills/pdf-fidelity`. The skill runs independently of the checkout.

## Command line

For a reusable executable, run `dotnet publish src/PdfFidelity.Cli -c Release -o artifacts/cli`.
Add that folder to your PATH. Run the following commands from any directory.

```sh
pdf-fidelity score reference.pdf candidate.pdf
pdf-fidelity compare reference.pdf candidate.pdf result
pdf-fidelity batch pairs.json results
pdf-fidelity pages reference.pdf candidate.pdf page-results
pdf-fidelity overlay reference.pdf candidate.pdf images 150 3
pdf-fidelity text candidate.pdf --page 2 --format json
pdf-fidelity build results
```

- `score` writes JSON with `referencePages`, `candidatePages`, `text`, `drift` and `ink`.
- `compare` and `batch` create an offline report, PNG overlays, JPEG previews, text files, JSON word bounds and `metrics.tsv`.
- `overlay` requires an empty output directory. It accepts optional DPI and a shared page limit. It defaults to 150 DPI and all shared pages.
- `text` uses one-based page numbers. JSON bounds are in points from the top left. Omit both options for plain text across all pages.
- `build` refreshes the report after you add `findings.json` in the output directory. It uses saved comparison data.
- Cancellation returns exit code 130.
- Differences are successful measurements. Invalid arguments and processing errors return nonzero exit codes.

### Check every page

Use `pages` for an uncapped comparison. It writes `pages.json` and 72 DPI images in an empty directory.
It identifies missing pages and differences in page dimensions. Scores aggregate the successfully measured pairs.
The default requires equal dimensions, 100% text and ink, and zero drift when measurable.
Add `--relaxed` to require equal dimensions, at least 80% text agreement and at most 3 points of measurable drift.
This mode still reports ink differences but ignores them for pass status.
Check `textMeasurable` on each page. A value of `false` means neither page has extractable words.
Two scans can pass relaxed mode even with 0% ink agreement. Inspect their overlays.
A missing or failed pair has `textMeasurable: null`.
Inspect the JSON status to decide whether to accept the results. A page processing error returns exit code 1.

### Compare multiple pairs

Each path is relative to the manifest. Use unique IDs starting with a letter or digit.
IDs accept ASCII letters, digits, hyphens and underscores.

```json
[
  {"id":"invoice","reference":"before/invoice.pdf","candidate":"after/invoice.pdf","short":"Invoice"},
  {"id":"receipt","reference":"before/receipt.pdf","candidate":"after/receipt.pdf","note":"Check the total"}
]
```

Each tab-separated metrics row contains `METRIC`, ID, reference pages, candidate pages, text percentage, drift and ink percentage.
Scores retain precision in `metrics.tsv`. The report rounds them only for display.
A drift value of `none` means no unique words matched. JSON uses `null`.
The optional [findings format](skills/pdf-fidelity/SKILL.md) supports review notes.

## Use the .NET library

```sh
dotnet add package Narity.PdfFidelity --version 0.1.0
```

```csharp
using Narity.PdfFidelity;

var pair = new PdfPair("invoice", "before.pdf", "after.pdf");
Comparison score = pair.Compare();
Console.WriteLine($"{score.ReferencePages} / {score.CandidatePages} pages");
Console.WriteLine($"Text {score.Text:F1}%   Ink {score.Ink:F1}%");
await FidelityReport.CreateAsync([pair], "result");
```

Use `PdfComparison.Compare(referenceBytes, candidateBytes)` for in-memory inputs.
Use `PdfInspection` for reading-order words, XML bounds, text, letter colours and image resolution.
Use `PageComparison.CompareDocuments` for uncapped measurements. It preserves layers and form appearances.
Use `PageComparison.ComparePages` with existing one-page PDFs. Use `PageComparison.Split` only when you need separate files.
Use `PdfPair.Read(path)` to load a batch and `FidelityReport.RebuildAsync(directory)` to add review notes.

## Interpret the results

| Metric | Measurement | Scope |
|---|---|---|
| Text | Longest common word subsequence per page divided by the sum of the larger word counts. Words read by line, left to right. | First 30 shared pages |
| Drift | Median distance between matching word origins. A word must have at least two characters and appear once on each page. | First 30 shared pages |
| Ink | F1 of dark pixels within one pixel of each other at 72 DPI. The grayscale cutoff is 160. | Common area of the first 10 shared pages |

Scanned pages can score 100% on text when neither file has extractable words. Use the ink score and overlays.
Inspect all pages when completeness matters. A perfect sampled score cannot establish identical documents.
Scores, page checks, overlays and text diagnostics use media boxes. Overlays pad unequal page sizes with white.
Measurements require the default PDF scale (`/UserUnit 1`). The `pages` command reports other scales as page errors.
PDFs must open without a user password. Cropped, editing-restricted PDFs with optional-content layers require an unrestricted copy.

The output includes document content. Review it before sharing. Only compare files you trust.

## Development

Run `dotnet test PdfFidelity.slnx -c Release`. Tests generate synthetic PDFs.
The library uses PdfPig, PDFtoImage, SkiaSharp and PDFsharp. These dependencies retain their respective licences.
The code and skill in this repository use the [MIT licence](LICENSE).
