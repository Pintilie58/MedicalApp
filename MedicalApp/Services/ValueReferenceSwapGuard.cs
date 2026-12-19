using System.Text.RegularExpressions;
using MedicalApp.Models;

namespace MedicalApp.Services
{
    /// <summary>
    /// A result printed with a comparator ("&lt; 0.15", "&gt; 1000") looks like a reference to the model, which then
    /// swaps the RESULT and REFERENCE columns (D-dimers: value "&lt;0.5", reference "&lt;0.15"). The PDF text keeps the
    /// lab's column order — value, unit, reference — so when that line proves the two were swapped, they are
    /// swapped back. Must run BEFORE <see cref="StatusValidator"/>.
    /// </summary>
    public static class ValueReferenceSwapGuard
    {
        public static int Apply(InterpretationResult? result, string? pdfText, ILogger? logger = null)
        {
            if (result?.KeyResults == null || string.IsNullOrWhiteSpace(pdfText)) return 0;
            var lines = pdfText.Replace("\r\n", "\n").Split('\n').Select(Norm).ToArray();
            int fixedCount = 0;
            foreach (var kr in result.KeyResults)
            {
                if (kr == null) continue;
                var v = Norm(kr.Value ?? "");
                var r = Norm(kr.ReferenceRange ?? "");
                var u = Norm(kr.Unit ?? "");
                if (v.Length == 0 || r.Length == 0 || u.Length == 0 || v == r) continue;
                if (r.Contains(" | ") || !Regex.IsMatch(v, @"\d") || !Regex.IsMatch(r, @"\d")) continue;
                var name = (kr.Parameter ?? "").Split('(')[0].Trim();
                if (name.Length < 2) continue;

                for (int i = 0; i < lines.Length; i++)
                {
                    if (lines[i].IndexOf(name, StringComparison.OrdinalIgnoreCase) < 0) continue;
                    // The value row can be the name line or the method line right under it.
                    var hit = Enumerable.Range(i, Math.Min(3, lines.Length - i)).Select(j => lines[j])
                        .FirstOrDefault(l => l.Contains(u, StringComparison.OrdinalIgnoreCase) && Has(l, v) && Has(l, r));
                    if (hit == null) continue;
                    int pu = hit.IndexOf(u, StringComparison.OrdinalIgnoreCase);
                    int pv = Pos(hit, v), pr = Pos(hit, r);
                    if (pr < pu && pv > pu)
                    {
                        logger?.LogWarning("ValueReferenceSwapGuard: '{Param}' value/reference were swapped ('{V}' / '{R}') — restored from the PDF line.",
                            kr.Parameter, kr.Value, kr.ReferenceRange);
                        (kr.Value, kr.ReferenceRange) = (kr.ReferenceRange, kr.Value);
                        fixedCount++;
                        // The model's explanation was written for the swapped numbers — keep only its first
                        // (descriptive) sentence and state the correct reading.
                        if (IsBelowUpperLimit(Norm(kr.Value ?? ""), Norm(kr.ReferenceRange ?? "")))
                        {
                            var first = PdfReportGenerator.SplitSentences(kr.Explanation ?? "").FirstOrDefault() ?? "";
                            kr.Explanation = (first + " " + string.Format(Loc.T("CensoredBelowNormal"), kr.Value, kr.ReferenceRange)).Trim();
                        }
                    }
                    break;
                }
            }
            return fixedCount;
        }

        // "<0.15" against "<0.5": certainly below the upper limit.
        private static bool IsBelowUpperLimit(string value, string reference)
        {
            var mv = Regex.Match(value, @"^[<≤]\s*(\d+(?:\.\d+)?)$");
            var mr = Regex.Match(reference, @"^[<≤]\s*(\d+(?:\.\d+)?)$");
            return mv.Success && mr.Success &&
                   double.Parse(mv.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) <=
                   double.Parse(mr.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
        }

        // "< 0.15" and "<0.15", "0,15" and "0.15" compare equal.
        private static string Norm(string s) =>
            Regex.Replace(Regex.Replace(s.Replace(',', '.').Replace('μ', 'µ'), @"([<>≤≥=])\s+", "$1"), @"\s+", " ").Trim();

        private static bool Has(string line, string token) => Pos(line, token) >= 0;

        // Whole-token position: "<0.5" must not match inside "<0.55".
        private static int Pos(string line, string token)
        {
            var m = Regex.Match(line, @"(?<![\w.])" + Regex.Escape(token) + @"(?![\w.])");
            return m.Success ? m.Index : -1;
        }
    }
}
