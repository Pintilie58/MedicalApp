using System.Globalization;
using System.Text.RegularExpressions;
using MedicalApp.Models;

namespace MedicalApp.Services
{
    /// <summary>
    /// Deterministic guard for references printed as an AGE TABLE (PSA: "&lt; 40 ani ≤1.4 | ≤ 50 ani ≤2.0 | …").
    /// The model sometimes copies an age bracket ("&lt;40") as the analyte limit, which would make any PSA
    /// below 40 ng/mL look normal. When the table and the patient's age are known, the row matching the age
    /// is selected here and written as "≤4.1 — 60–70 ani". Must run BEFORE <see cref="StatusValidator"/>.
    /// </summary>
    public static class AgeBandedRangeResolver
    {
        public sealed record Correction(string Parameter, string? From, string To);

        private const string Words = @"(?:ani|an|years?|yrs?|ans|años|anos|anni|jahre)";
        private const string Lim = @"(?<lop><=|≤|<)?\s*(?<lim>\d+(?:[.,]\d+)?)";

        private static readonly Regex RowRx = new(
            @"(?:(?<a1>\d{1,3})\s*[-–]\s*(?<a2>\d{1,3})|(?<aop><=|≤|<|>=|≥|>)\s*(?<age>\d{1,3}))\s*(?<w>" + Words + @")\b\.?\s*:?\s*" + Lim,
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private sealed record Row(string? AgeOp, int A1, int A2, string Word, string LimOp, string LimText, double Limit);

        public static List<Correction> Resolve(InterpretationResult? result, int? contextAge, ILogger? logger = null)
        {
            var fixes = new List<Correction>();
            if (result?.KeyResults == null) return fixes;
            var age = ParseAge(result.PatientInfo?.Age) ?? contextAge;
            if (age is not (>= 0 and <= 120)) return fixes;

            foreach (var kr in result.KeyResults)
            {
                if (kr == null) continue;
                var rows = ParseRows((kr.AnalyteLineRaw ?? "") + " | " + (kr.ReferenceRange ?? ""));
                if (rows.Count < 2) continue;
                var pick = rows.FirstOrDefault(r => Matches(r, age.Value));
                if (pick == null) continue;

                var to = $"{pick.LimOp}{pick.LimText} — {Label(rows, pick)}";
                if (string.Equals(kr.ReferenceRange?.Trim(), to, StringComparison.Ordinal)) continue;
                fixes.Add(new Correction(kr.Parameter, kr.ReferenceRange, to));
                kr.ReferenceRange = to;
            }

            if (fixes.Count > 0 && logger != null)
                logger.LogWarning("AgeBandedRangeResolver (age {Age}) set {Count} age-table reference(s):\n{Details}", age, fixes.Count,
                    string.Join("\n", fixes.Select(f => $"  {f.Parameter}: '{f.From}' -> '{f.To}'")));
            return fixes;
        }

        private static List<Row> ParseRows(string text)
        {
            var rows = new List<Row>();
            foreach (Match m in RowRx.Matches(text))
            {
                if (!double.TryParse(m.Groups["lim"].Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var lim)) continue;
                var limOp = m.Groups["lop"].Value == "<" ? "<" : "≤";
                if (m.Groups["a1"].Success)
                    rows.Add(new Row(null, int.Parse(m.Groups["a1"].Value), int.Parse(m.Groups["a2"].Value), m.Groups["w"].Value, limOp, m.Groups["lim"].Value, lim));
                else
                {
                    var op = m.Groups["aop"].Value.Replace("<=", "≤").Replace(">=", "≥");
                    var a = int.Parse(m.Groups["age"].Value);
                    rows.Add(new Row(op, a, a, m.Groups["w"].Value, limOp, m.Groups["lim"].Value, lim));
                }
            }
            // The same table read twice (raw line + model's copy) — keep the first occurrence of each row.
            return rows.GroupBy(r => (r.AgeOp, r.A1, r.A2, r.Limit)).Select(g => g.First()).ToList();
        }

        private static bool Matches(Row r, int age) => r.AgeOp switch
        {
            null => age >= r.A1 && age <= r.A2,
            "<" => age < r.A1,
            "≤" => age <= r.A1,
            ">" => age > r.A1,
            "≥" => age >= r.A1,
            _ => false
        };

        // "60–70 ani" for an upper-bound row that follows another upper-bound row; otherwise as printed.
        private static string Label(List<Row> rows, Row r)
        {
            if (r.AgeOp == null) return $"{r.A1}–{r.A2} {r.Word}";
            var i = rows.IndexOf(r);
            if (r.AgeOp is "≤" or "<" && i > 0 && rows[i - 1].AgeOp is "≤" or "<")
                return $"{rows[i - 1].A1}–{r.A1} {r.Word}";
            return $"{r.AgeOp}{r.A1} {r.Word}";
        }

        private static int? ParseAge(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var m = Regex.Match(text, @"\d{1,3}");
            return m.Success && int.TryParse(m.Value, out var a) ? a : null;
        }
    }
}
