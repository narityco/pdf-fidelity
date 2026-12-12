---
name: pdf-fidelity
description: Compare a reference PDF with a candidate PDF or a batch of PDF pairs. Measure text agreement, position drift and ink coverage. Inspect overlays and word bounds and produce an offline HTML report.
---

# Compare PDF fidelity

Use the .NET 10 SDK. On Debian and Ubuntu the rasterizer also needs `libfontconfig1`.
Set `SKILL` to the directory containing this file. The adjacent launcher restores Narity.PdfFidelity 0.2.0 from NuGet.org.
It processes the input files locally. Keep originals and generated content private unless the user approves sharing.

## Compare

Confirm which file is the reference if the order is unclear. Use absolute paths and an empty output directory.

```sh
dotnet run --file "$SKILL/compare.cs" -- compare "$REFERENCE" "$CANDIDATE" "$OUTPUT"
```

For scores alone, use `score "$REFERENCE" "$CANDIDATE"`. It writes JSON.
For multiple comparisons use `batch "$MANIFEST" "$OUTPUT"`. Save a JSON array with paths relative to the manifest.

```json
[
  {"id":"sample","reference":"baseline.pdf","candidate":"new.pdf","short":"Sample"}
]
```

## Inspect

1. Read `metrics.tsv`. Each row lists the ID after `METRIC`, then both page counts, text %, drift in points and ink %.
2. Report page count mismatches separately. Scores and overlays cover shared pages only.
3. Inspect each `diff-<id>/page*-c-overlay.png` in scope. A single comparison uses `pair` as its ID.
   Black indicates reference ink. Blue indicates candidate ink. Offset marks indicate movement.
4. Check `diagnostics/<id>-reference.txt` and `<id>-ours.txt` against their JSON bounds before describing a missing or moved value.
   The `-ours` files represent the candidate. Bounds use points measured from the top left.
5. Text measures word agreement in line order. Drift uses unique matching words of two or more characters.
   Both use up to 30 shared pages. A missing drift value means no eligible matches.
   Ink measures coverage within one point on up to 10 shared pages. Check images directly for scanned PDFs.
6. State the page range inspected and distinguish observed differences from possible causes.

For long PDFs, page count changes or a full audit, run the uncapped comparison in a second empty directory.

```sh
dotnet run --file "$SKILL/compare.cs" -- pages "$REFERENCE" "$CANDIDATE" "$PAGES"
```

Inspect `pages.json` for dimensions, missing pages, per-page scores and processing errors.
Report errors separately. The aggregate includes only successfully compared pairs.

For one page of text or a new set of overlay images, use the same launcher.

```sh
dotnet run --file "$SKILL/compare.cs" -- text "$CANDIDATE" --page 1 --format json
dotnet run --file "$SKILL/compare.cs" -- overlay "$REFERENCE" "$CANDIDATE" "$IMAGES" 150 1
```

## Add findings

Optionally save `findings.json` inside the output directory. Rank observations by impact.
Use `high`, `med`, `low` or `good` for severity. Use verified evidence for each finding.

```json
[
  {"sev":"med","t":"Total moved","w":"Page 1","d":"The total is 4 pt lower in the candidate.","issue":"untracked"}
]
```

```sh
dotnet run --file "$SKILL/compare.cs" -- build "$OUTPUT"
```

Return the path to `fidelity.html`, both page counts, the three measurements and the most important differences.
Do not infer identical documents from sampled scores.
