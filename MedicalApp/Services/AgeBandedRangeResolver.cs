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

        private static readonly Regex AgeWordRx = new(@"\b" + Words + @"\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private static string BaseName(string? parameter) => (parameter ?? "").Split('(')[0].Trim();

        private sealed record Row(string? AgeOp, int A1, int A2, string Word, string LimOp, string LimText, double Limit);

        public static List<Correction> Resolve(InterpretationResult? result, int? contextAge, ILogger? logger = null,
            string? extractedText = null)
        {
            var fixes = new List<Correction>();
            if (result?.KeyResults == null) return fixes;
            var age = ParseAge(result.PatientInfo?.Age) ?? contextAge;
            if (age is not (>= 0 and <= 120)) return fixes;

            var touched = new List<(KeyResult Kr, string? Original, string Table)>();
            foreach (var kr in result.KeyResults)
            {
                if (kr == null) continue;
                var full = PrintedTable(kr);
                var rows = ParseRows(full ?? (kr.AnalyteLineRaw ?? "") + " ¦ " + (kr.ReferenceRange ?? ""));
                // PDF-text fallback ONLY when the model itself marked this analyte as age-banded
                // (its reference mentions "ani"/"years"…). Otherwise a neighbour's table (PSA under
                // CA 19-9) could be attached to the wrong analyte.
                if (rows.Count < 2 && extractedText != null && AgeWordRx.IsMatch(kr.ReferenceRange ?? ""))
                {
                    var others = result.KeyResults.Where(o => o != null && !ReferenceEquals(o, kr))
                        .Select(o => BaseName(o.Parameter)).Where(n => n.Length >= 3).Distinct().ToList();
                    full = FindInText(kr, extractedText, others);
                    rows = full == null ? rows : ParseRows(full);
                }
                if (rows.Count < 2) continue;
                var pick = rows.FirstOrDefault(r => Matches(r, age.Value));
                if (pick == null) continue;

                var to = $"{pick.LimOp}{pick.LimText} — {Label(rows, pick)}" + (full != null ? " | " + full : "");
                if (string.Equals(kr.ReferenceRange?.Trim(), to, StringComparison.Ordinal)) continue;
                fixes.Add(new Correction(kr.Parameter, kr.ReferenceRange, to));
                touched.Add((kr, kr.ReferenceRange, full ?? to));
                kr.ReferenceRange = to;
            }

            // The same age table on two analytes means one of them got a neighbour's table:
            // undo it on every analyte whose own reference never mentioned an age bracket.
            foreach (var g in touched.GroupBy(t => t.Table).Where(g => g.Count() > 1))
            {
                // Prefer the PDF layout: the owner is the analyte whose own line starts that table.
                var owners = extractedText == null ? new List<KeyResult>() : g.Where(t =>
                {
                    var others = result.KeyResults.Where(o => o != null && !ReferenceEquals(o, t.Kr))
                        .Select(o => BaseName(o.Parameter)).Where(n => n.Length >= 3).Distinct().ToList();
                    return FindInText(t.Kr, extractedText, others) != null;
                }).Select(t => t.Kr).ToList();
                foreach (var t in g.Where(t => owners.Count > 0 ? !owners.Contains(t.Kr) : !AgeWordRx.IsMatch(t.Original ?? "")))
                {
                    t.Kr.ReferenceRange = t.Original;
                    fixes.RemoveAll(f => f.Parameter == t.Kr.Parameter && f.From == t.Original);
                }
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

        // The lab's complete wording: the part after " | " (prompt format) or the whole field when it holds the table.
        private static string? PrintedTable(KeyResult kr)
        {
            var rr = (kr.ReferenceRange ?? "").Trim();
            var i = rr.IndexOf(" | ", StringComparison.Ordinal);
            var tail = i > 0 ? rr[(i + 3)..].Trim() : rr;
            return ParseRows(tail).Count >= 2 ? tail : null;
        }

        // Fallback: the age table must START on the analyte's own line (lab table layout) and the block
        // stops at the first line that names another analyte, a section marker, a blank line or a new table row.
        private static string? FindInText(KeyResult kr, string text, List<string> otherNames)
        {
            var name = BaseName(kr.Parameter);
            if (name.Length < 2) return null;
            var lines = text.Replace("\r\n", "\n").Split('\n');
            string? found = null;
            for (int i = 0; i < lines.Length; i++)
            {
                var at = lines[i].IndexOf(name, StringComparison.OrdinalIgnoreCase);
                if (at < 0) continue;
                var own = lines[i][(at + name.Length)..];
                if (NamesOther(own, otherNames)) continue;
                var firstRow = RowRx.Match(own);
                if (!firstRow.Success) continue;

                var block = new List<string> { own[firstRow.Index..].Trim() };
                for (int j = i + 1; j < Math.Min(lines.Length, i + 14); j++)
                {
                    var l = lines[j].Trim();
                    if (l.Length == 0 || Regex.IsMatch(l, @"^[A-Z]{2,6}$")) break;
                    var cut = FirstOther(l, otherNames);
                    if (cut >= 0)
                    {
                        // Keep the lab note's tail ("…din acelasi ser.") but nothing of the next analyte / marker.
                        var head = Regex.Replace(l[..cut], @"\s+[A-Z]{2,6}\s*$", "").Trim();
                        if (head.Length > 0) block.Add(head);
                        break;
                    }
                    if (!RowRx.IsMatch(l) && Regex.IsMatch(l, @"\S\s{3,}\S")) break;
                    block.Add(l);
                }
                var result = string.Join(" ", block);
                var caption = (kr.AnalyteLineRaw ?? "").Trim();
                if (caption.Length > 3) result = result.Replace(caption, " ");
                result = Regex.Replace(result, @"\b(?:Ser|Sange|Plasma|Urina)\s*/\s*[^≤<>]*?\([^)]*\)", " ");
                result = Regex.Replace(result, @"\s+", " ").Trim();
                if (ParseRows(result).Count < 2) continue;
                if (found != null && found != result) return null; // ambiguous: two different tables → do nothing
                found = result;
            }
            return found;
        }

        private static bool NamesOther(string line, List<string> otherNames) => FirstOther(line, otherNames) >= 0;

        private static int FirstOther(string line, List<string> otherNames) =>
            otherNames.Select(n => line.IndexOf(n, StringComparison.OrdinalIgnoreCase)).Where(i => i >= 0).DefaultIfEmpty(-1).Min();

        private static int? ParseAge(string? text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var m = Regex.Match(text, @"\d{1,3}");
            return m.Success && int.TryParse(m.Value, out var a) ? a : null;
        }
    }
}
