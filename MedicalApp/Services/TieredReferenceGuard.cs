using System.Globalization;
using System.Text.RegularExpressions;
using MedicalApp.Models;

namespace MedicalApp.Services
{
    /// <summary>
    /// Labelled tiers printed as the reference ("Carență: &lt;12 — Nivel insuficient: 12-20 — Nivel suficient: &gt;20-160",
    /// vitamin D, B12, ferritin…): the model copies an arbitrary tier into the column. The tier holding the value
    /// becomes the shown reference ("Nivel suficient: &gt;20-160 | &lt;all tiers&gt;") and the status follows the tier
    /// labelled normal/sufficient/optimal. Lipid/glucose risk targets and age tables are left to their own rules.
    /// Must run BEFORE <see cref="StatusValidator"/>.
    /// </summary>
    public static class TieredReferenceGuard
    {
        private const string N = @"\d+(?:[.,]\d+)?";
        private static readonly Regex TierRx = new(
            @"(?<label>\p{L}[\p{L}\p{M} .'’()-]{1,40}?)\s*:\s*(?<range>(?:[<>≤≥]\s*=?\s*)?" + N + @"(?:\s*[-–]\s*" + N + @")?)(?:\s*(?<unit>[\p{L}µ]+/[\p{L}\d]+|%))?",
            RegexOptions.Compiled);

        // Whole words: "insuficient" must not count as "suficient".
        private static readonly Regex NormalWordRx = new(
            @"\b(suficient[aă]?|normal[aăe]?|optim[aă]?|adecvat[aă]?|dezirabil[aă]?|sufficient|optimal|adequate|desirable|suffisante?|optimale?|ad[ée]quate?|suficiente|[óo]ptim[oa]|adecuad[oa]|ausreichend|sufficiente|ottimale|adeguat[oa]|adequad[oa])\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex NotNormalRx = new(
            @"\b(aproape|near|borderline|limit[aă]|presque|casi|quase|quasi|nahezu|grenzwertig|sub-?optim\w*)\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex SkipRx = new(
            @"\b(ani|years?|ans|años|jahre|anni|anos|vârst\w*|varst\w*|age|âge|edad|alter|et[àa]|idade|risc\w*|risk\w*|risque|riesgo|risiko|rischio|deficien\w*\s+de\s+risc|femei\w*|b[ăa]rba\w*|women|men|male|female|copii|children)\b",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex LipidGlucoseRx = new(
            @"colesterol|cholesterol|ldl|hdl|trigli|triglyc|glucoz|glicem|glucose|hba1c|hemoglobin[aă]?\s+glic|glycated",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private sealed record Tier(string Label, string Range, double? Lo, double? Hi, bool LoInc, bool HiInc, bool Normal);

        public static int Apply(InterpretationResult? result, ILogger? logger = null)
        {
            if (result?.KeyResults == null) return 0;
            int changed = 0;
            foreach (var kr in result.KeyResults)
            {
                if (kr == null) continue;
                var rr = (kr.ReferenceRange ?? "").Trim();
                if (rr.Length == 0 || LipidGlucoseRx.IsMatch(kr.Parameter ?? "") || LipidGlucoseRx.IsMatch(kr.ParameterNormalizedEn ?? "")) continue;
                if (!StatusValidator.TryParseValue(kr.Value, out var v) || Regex.IsMatch(kr.Value ?? "", @"[<>≤≥]")) continue;

                var tiers = Parse(rr);
                if (tiers == null || tiers.Count(t => t.Normal) != 1) continue;
                var hits = tiers.Where(t => Contains(t, v)).ToList();
                if (hits.Count != 1) continue;
                var hit = hits[0];
                var normal = tiers.First(t => t.Normal);

                var status = hit.Normal ? "normal"
                    : (hit.Hi ?? double.MaxValue) <= (normal.Lo ?? double.MinValue) ? "low"
                    : (hit.Lo ?? double.MinValue) >= (normal.Hi ?? double.MaxValue) ? "high" : null;
                if (status == null) continue;

                var head = hit.Label + ": " + hit.Range;
                var full = string.Join(" — ", tiers.Select(t => t.Label + ": " + t.Range + (Unit(rr, t) is { } u ? " " + u : "")));
                var to = head.Length <= 40 ? head + " | " + full : full;
                bool rangeChanged = !string.Equals(rr, to, StringComparison.Ordinal);
                if (!rangeChanged && kr.Status == status) continue;

                logger?.LogWarning("TieredReferenceGuard: '{Param}' value {V}: reference '{From}' -> '{To}', status '{S0}' -> '{S1}'",
                    kr.Parameter, kr.Value, rr, to, kr.Status, status);
                kr.ReferenceRange = to;
                kr.Status = status;
                kr.AnalyteLineRaw = StripLabels(kr.AnalyteLineRaw, tiers);
                changed++;
            }
            return changed;
        }

        private static List<Tier>? Parse(string rr)
        {
            var seen = new Dictionary<string, Tier>(StringComparer.OrdinalIgnoreCase);
            foreach (Match m in TierRx.Matches(rr))
            {
                var label = Regex.Replace(m.Groups["label"].Value, @"\s+", " ").Trim(' ', '-', '(', ')');
                if (label.Length < 3) continue;
                if (SkipRx.IsMatch(label)) return null;
                var range = Regex.Replace(m.Groups["range"].Value, @"\s+", "");
                if (!TryRange(range, out var lo, out var hi, out var loInc, out var hiInc)) continue;
                bool normal = NormalWordRx.IsMatch(label) && !NotNormalRx.IsMatch(label);
                var tier = new Tier(label, range, lo, hi, loInc, hiInc, normal);
                if (seen.TryGetValue(label, out var prev) && prev.Range != range) return null;
                seen[label] = tier;
            }
            if (seen.Count < 2) return null;
            return seen.Values.OrderBy(t => t.Lo ?? double.MinValue).ThenBy(t => t.Hi ?? double.MaxValue).ToList();
        }

        // "<12", "12-20", ">20", and the lab shorthand ">20-160" (above 20, up to 160).
        private static bool TryRange(string s, out double? lo, out double? hi, out bool loInc, out bool hiInc)
        {
            lo = hi = null; loInc = hiInc = true;
            var m = Regex.Match(s.Replace(',', '.'), @"^(?<op>[<>≤≥]=?)?(?<a>\d+(?:\.\d+)?)(?:[-–](?<b>\d+(?:\.\d+)?))?$");
            if (!m.Success) return false;
            double a = double.Parse(m.Groups["a"].Value, CultureInfo.InvariantCulture);
            var op = m.Groups["op"].Value;
            if (m.Groups["b"].Success)
            {
                double b = double.Parse(m.Groups["b"].Value, CultureInfo.InvariantCulture);
                if (b < a || op.StartsWith("<") || op.StartsWith("≤")) return false;
                lo = a; hi = b; loInc = op is "" or ">=" or "≥";
                return true;
            }
            switch (op)
            {
                case "<": hi = a; hiInc = false; return true;
                case "<=": case "≤": hi = a; return true;
                case ">": lo = a; loInc = false; return true;
                case ">=": case "≥": lo = a; return true;
                default: return false;
            }
        }

        private static bool Contains(Tier t, double v) =>
            (t.Lo == null || (t.LoInc ? v >= t.Lo : v > t.Lo)) && (t.Hi == null || (t.HiInc ? v <= t.Hi : v < t.Hi));

        private static string? Unit(string rr, Tier t)
        {
            var m = Regex.Match(rr, Regex.Escape(t.Label) + @"\s*:\s*[<>≤≥=\s\d.,–-]+?\s*(?<u>[\p{L}µ]+/[\p{L}\d]+|%)", RegexOptions.IgnoreCase);
            return m.Success ? m.Groups["u"].Value : null;
        }

        // "-Ser - ELISA (ALEGRIA) Nivel insuficient: 12-20 ng/ml" -> "-Ser - ELISA (ALEGRIA)"
        private static string? StripLabels(string? line, List<Tier> tiers)
        {
            if (string.IsNullOrWhiteSpace(line)) return line;
            var s = line;
            foreach (var t in tiers)
                s = Regex.Replace(s, Regex.Escape(t.Label) + @"\s*:?\s*([<>≤≥=\s\d.,–-]*\s*[\p{L}µ%]+/[\p{L}]+|[<>≤≥=\s\d.,–-]*)", " ", RegexOptions.IgnoreCase);
            return Regex.Replace(s, @"\s+", " ").Trim();
        }
    }
}
