namespace Narity.PdfFidelity;

/// <summary>Page counts, text and ink percentages, and median unique-word drift in points.</summary>
public sealed record Comparison(int ReferencePages, int CandidatePages, double Text, double? Drift, double Ink);

public static class PdfComparison
{
    // Text and position use 30 shared pages. Ink uses 10 because rasterization costs more.
    private const int TextPages = 30;
    private const int InkPages = 10;

    /// <summary>Compares the shared pages of two PDFs. Text matches words in line order, across each baseline.
    /// Drift measures words occurring once per page in both PDFs. Ink measures coverage within 1 pt at 72 dpi.</summary>
    public static Comparison Compare(byte[] reference, byte[] candidate) => Compare(reference, candidate, default);

    public static Comparison Compare(byte[] reference, byte[] candidate, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        int referencePages = PageCount(reference);
        int candidatePages = PageCount(candidate);
        int shared = Math.Min(referencePages, candidatePages);
        if (shared == 0)
        {
            return new Comparison(referencePages, candidatePages, 0, null, 0);
        }

        int sampled = Math.Min(shared, TextPages);
        reference = PdfInput.MediaBox(reference, sampled, cancellationToken);
        candidate = PdfInput.MediaBox(candidate, sampled, cancellationToken);
        List<List<Word>> referenceWords = ReadLines(reference, sampled, cancellationToken);
        List<List<Word>> candidateWords = ReadLines(candidate, sampled, cancellationToken);
        long matched = 0;
        long total = 0;
        var distances = new List<double>();
        for (int page = 0; page < Math.Min(referenceWords.Count, candidateWords.Count); page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            List<Word> a = referenceWords[page];
            List<Word> b = candidateWords[page];
            total += Math.Max(a.Count, b.Count);
            matched += CommonSubsequenceLength(a, b, cancellationToken);
            distances.AddRange(UniqueWordDistances(a, b));
        }

        InkCounts ink = default;
        for (int page = 0; page < Math.Min(shared, InkPages); page++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var first = PdfInspection.RenderPage(reference, page);
            cancellationToken.ThrowIfCancellationRequested();
            ink += MeasureInk(first, PdfInspection.RenderPage(candidate, page));
        }
        cancellationToken.ThrowIfCancellationRequested();
        return new Comparison(
            referencePages,
            candidatePages,
            total == 0 ? 100 : 100.0 * matched / total,
            Median(distances),
            100 * ink.F1
        );
    }

    public sealed record Word(string Text, double X, double Y);

    private static int PageCount(byte[] pdf) => PdfInspection.PageCount(pdf);

    public static List<List<Word>> LineWords(byte[] pdf, int pages) => ReadLines(PdfInput.MediaBox(pdf, pages), pages);

    private static List<List<Word>> ReadLines(byte[] pdf, int pages, CancellationToken cancellationToken = default) =>
        [
            .. PdfInspection
                .ReadLines(pdf, pages, cancellationToken)
                .Select(page => page.Select(word => new Word(word.Text, word.XMin, word.YMin)).ToList()),
        ];

    /// <summary>The length of the longest common subsequence of the two pages' word texts.</summary>
    public static int CommonSubsequenceLength(IReadOnlyList<Word> a, IReadOnlyList<Word> b) =>
        CommonSubsequenceLength(a, b, default);

    internal static int CommonSubsequenceLength(
        IReadOnlyList<Word> a,
        IReadOnlyList<Word> b,
        CancellationToken cancellationToken
    )
    {
        int start = 0, endA = a.Count, endB = b.Count;
        while (start < endA && start < endB && a[start].Text == b[start].Text)
        {
            start++;
        }
        while (endA > start && endB > start && a[endA - 1].Text == b[endB - 1].Text)
        {
            endA--;
            endB--;
        }

        int common = start + (a.Count - endA);
        if (start == endA || start == endB)
        {
            return common;
        }
        int width = endB - start;
        var previous = new int[width + 1];
        var current = new int[width + 1];
        for (int i = start; i < endA; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string word = a[i].Text;
            for (int j = 1; j <= width; j++)
            {
                current[j] = word == b[start + j - 1].Text
                    ? previous[j - 1] + 1
                    : Math.Max(previous[j], current[j - 1]);
            }
            (previous, current) = (current, previous);
        }
        return common + previous[width];
    }

    /// <summary>The distance between the top-left corners of each word of two or more characters
    /// that occurs exactly once on the page in both lists.</summary>
    public static IEnumerable<double> UniqueWordDistances(IReadOnlyList<Word> a, IReadOnlyList<Word> b)
    {
        Dictionary<string, Word> uniqueB = b.GroupBy(w => w.Text, StringComparer.Ordinal)
            .Where(g => g.Count() == 1)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        return a.GroupBy(w => w.Text, StringComparer.Ordinal)
            .Where(g => g.Key.Length > 1 && g.Count() == 1 && uniqueB.ContainsKey(g.Key))
            .Select(g =>
                Math.Sqrt(Math.Pow(uniqueB[g.Key].X - g.First().X, 2) + Math.Pow(uniqueB[g.Key].Y - g.First().Y, 2))
            );
    }

    public static double? Median(List<double> values)
    {
        if (values.Count == 0)
        {
            return null;
        }
        values.Sort();
        int middle = values.Count / 2;
        return values.Count % 2 == 1 ? values[middle] : (values[middle - 1] + values[middle]) / 2;
    }

    /// <summary>A grayscale page, one byte per pixel, row by row.</summary>
    public sealed record Gray(int Width, int Height, byte[] Pixels);

    /// <summary>The F1 score of ink agreement over all page pairs. A pixel darker than 160 is ink.
    /// One side's ink counts as covered when the other side has ink within one pixel, so a 1 pt
    /// shift still agrees. Pages crop to their shared size.</summary>
    public static double InkF1(IReadOnlyList<Gray> reference, IReadOnlyList<Gray> candidate)
    {
        InkCounts sum = default;
        for (int page = 0; page < Math.Min(reference.Count, candidate.Count); page++)
        {
            sum += MeasureInk(reference[page], candidate[page]);
        }
        return sum.F1;
    }

    internal readonly record struct InkCounts(
        long Reference,
        long Candidate,
        long MatchedReference,
        long MatchedCandidate
    )
    {
        internal double F1
        {
            get
            {
                double recall = Reference == 0 ? 1 : (double)MatchedReference / Reference;
                double precision = Candidate == 0 ? 1 : (double)MatchedCandidate / Candidate;
                return recall + precision == 0 ? 0 : 2 * recall * precision / (recall + precision);
            }
        }

        public static InkCounts operator +(InkCounts a, InkCounts b) =>
            new(
                a.Reference + b.Reference,
                a.Candidate + b.Candidate,
                a.MatchedReference + b.MatchedReference,
                a.MatchedCandidate + b.MatchedCandidate
            );
    }

    internal static InkCounts MeasureInk(Gray a, Gray b)
    {
        long referenceInk = 0;
        long candidateInk = 0;
        long referenceCovered = 0;
        long candidateCovered = 0;
        int width = Math.Min(a.Width, b.Width);
        int height = Math.Min(a.Height, b.Height);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool left = IsInk(a, x, y);
                bool right = IsInk(b, x, y);
                if (left)
                {
                    referenceInk++;
                    referenceCovered += right || HasInkNear(b, x, y, width, height) ? 1 : 0;
                }
                if (right)
                {
                    candidateInk++;
                    candidateCovered += left || HasInkNear(a, x, y, width, height) ? 1 : 0;
                }
            }
        }

        return new InkCounts(referenceInk, candidateInk, referenceCovered, candidateCovered);
    }

    private static bool IsInk(Gray page, int x, int y) => page.Pixels[(y * page.Width) + x] < 160;

    private static bool HasInkNear(Gray page, int x, int y, int width, int height)
    {
        for (int ny = Math.Max(0, y - 1); ny <= Math.Min(height - 1, y + 1); ny++)
        {
            for (int nx = Math.Max(0, x - 1); nx <= Math.Min(width - 1, x + 1); nx++)
            {
                if (IsInk(page, nx, ny))
                {
                    return true;
                }
            }
        }
        return false;
    }
}
