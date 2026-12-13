using System.Text.RegularExpressions;
using PdfSolverMvc.Models;

namespace PdfSolverMvc.Services;

public static class PdfPageAccuracyEstimator
{
    private static readonly Regex TokenSplitRegex = new(@"[^\w\.\-\/#°]+", RegexOptions.Compiled);

    public static void Apply(PdfPageContent page, IReadOnlyList<string> selectableSourceWords)
    {
        if (selectableSourceWords.Count == 0)
        {
            page.GroundTruthAvailable = false;
            page.WordAccuracy = null;
            page.AccuracyStatus = "Not measurable: no selectable source text is available.";
            return;
        }

        page.GroundTruthAvailable = true;
        page.WordAccuracy = EvaluateCoverage(selectableSourceWords, page.TableRows).CoveragePercent;
        page.AccuracyStatus = "Estimated source-word coverage; this is not human-verified OCR accuracy.";
    }

    public static (double CoveragePercent, List<string> MissingSamples) EvaluateCoverage(
        IReadOnlyList<string> sourceTokens,
        IEnumerable<List<string>> extractedRows)
    {
        var refTokens = TokenizeWords(sourceTokens);
        if (refTokens.Count == 0) return (100.0, new List<string>());

        var extFreq = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in extractedRows)
        {
            foreach (var cell in row)
            {
                if (string.IsNullOrWhiteSpace(cell)) continue;
                foreach (var tok in TokenizeSingle(cell.Replace("~~", "")))
                {
                    extFreq[tok] = extFreq.TryGetValue(tok, out int n) ? n + 1 : 1;
                }
            }
        }

        int matched = 0;
        var missing = new List<string>();
        foreach (var tok in refTokens)
        {
            if (extFreq.TryGetValue(tok, out int count) && count > 0)
            {
                extFreq[tok] = count - 1;
                matched++;
            }
            else if (missing.Count < 8)
            {
                missing.Add(tok);
            }
        }

        double pct = Math.Round((matched * 100.0) / Math.Max(1, refTokens.Count), 1);
        return (pct, missing);
    }

    private static List<string> TokenizeWords(IReadOnlyList<string> words)
    {
        var list = new List<string>(words.Count);
        foreach (var w in words) list.AddRange(TokenizeSingle(w));
        return list;
    }

    private static List<string> TokenizeSingle(string text)
    {
        var list = new List<string>();
        foreach (var part in TokenSplitRegex.Split(text))
        {
            var t = part.Trim();
            if (t.Length > 0 && t.Any(char.IsLetterOrDigit)) list.Add(t);
        }
        return list;
    }
}
