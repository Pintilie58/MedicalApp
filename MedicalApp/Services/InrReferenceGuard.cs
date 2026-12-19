using System.Text.RegularExpressions;
using MedicalApp.Models;

namespace MedicalApp.Services
{
    /// <summary>
    /// INR: labs often print only the THERAPEUTIC targets (2.0–3.0 …). When no normal range is printed,
    /// the reference becomes "0.8-1.2 — without anticoagulants | &lt;lab text&gt;" and the anticoagulant
    /// sentence is guaranteed in the explanation. Must run BEFORE <see cref="StatusValidator"/>.
    /// </summary>
    public static class InrReferenceGuard
    {
        private static readonly HashSet<string> InrLoinc = new() { "6301-6", "34714-6", "46418-0", "38875-1", "52129-4" };
        private static readonly Regex InrNameRx = new(@"(^|[^A-Za-z])INR([^A-Za-z]|$)|international\s+normali[sz]ed\s+ratio",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static int Apply(InterpretationResult? result, ILogger? logger = null)
        {
            if (result?.KeyResults == null) return 0;
            int changed = 0;
            foreach (var kr in result.KeyResults)
            {
                if (kr == null || !IsInr(kr)) continue;
                var rr = (kr.ReferenceRange ?? "").Trim();
                if (!HasNormalRange(rr))
                {
                    var printed = ReferenceRangeDisplay.Full(rr);
                    var to = "0.8-1.2 — " + Loc.T("InrNoAnticoagLabel") + (printed.Length > 0 && !HasNormalRange(printed) ? " | " + printed : "");
                    logger?.LogWarning("InrReferenceGuard: '{Param}' reference '{From}' -> '{To}'", kr.Parameter, rr, to);
                    kr.ReferenceRange = to;
                    changed++;
                }
                var note = Loc.T("InrAnticoagNote");
                var expl = kr.Explanation ?? "";
                if (expl.IndexOf("anticoag", StringComparison.OrdinalIgnoreCase) < 0 &&
                    expl.IndexOf("Antikoag", StringComparison.OrdinalIgnoreCase) < 0)
                    kr.Explanation = (expl.TrimEnd() + " " + note).Trim();
            }
            return changed;
        }

        private static bool IsInr(KeyResult kr) =>
            (kr.LoincCode != null && InrLoinc.Contains(kr.LoincCode)) ||
            InrNameRx.IsMatch(kr.Parameter ?? "") || InrNameRx.IsMatch(kr.ParameterNormalizedEn ?? "");

        // A printed NORMAL range: the selected/short part parses to an interval that ends at or below 1.5.
        private static bool HasNormalRange(string rr)
        {
            if (rr.Length == 0) return false;
            var shortPart = ReferenceRangeDisplay.Short(rr);
            if (!StatusValidator.TryParseRange(shortPart, out var lo, out var hi, out _, out _)) return false;
            return hi is > 0 and <= 1.5 && (lo ?? 0) < 1.0;
        }
    }
}
