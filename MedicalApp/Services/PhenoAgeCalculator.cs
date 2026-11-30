using System.Globalization;
using System.Text.RegularExpressions;
using MedicalApp.Models;

namespace MedicalApp.Services
{
    // Deterministic PhenoAge (Levine 2018, original constants). Runs after the
    // C# corrections and LOINC; never touches the interpretation itself.
    public static class PhenoAgeCalculator
    {
        public static readonly string[] Keys =
            { "albumin", "creatinine", "glucose", "crp", "lymphocytes", "mcv", "rdw", "alp", "wbc" };

        private static readonly Dictionary<string, double> Coef = new()
        {
            ["albumin"] = -0.0336, ["creatinine"] = 0.0095, ["glucose"] = 0.1953, ["crp"] = 0.0954,
            ["lymphocytes"] = -0.0120, ["mcv"] = 0.0268, ["rdw"] = 0.3306, ["alp"] = 0.00188, ["wbc"] = 0.0554
        };

        // Typical healthy-adult values used as the "neutral" point for the per-marker impact.
        private static readonly Dictionary<string, double> Reference = new()
        {
            ["albumin"] = 45, ["creatinine"] = 80, ["glucose"] = 5.0, ["crp"] = 0.1, ["lymphocytes"] = 30,
            ["mcv"] = 90, ["rdw"] = 13.0, ["alp"] = 70, ["wbc"] = 6.0
        };

        private static readonly Dictionary<string, string> FinalUnit = new()
        {
            ["albumin"] = "g/L", ["creatinine"] = "µmol/L", ["glucose"] = "mmol/L", ["crp"] = "mg/dL",
            ["lymphocytes"] = "%", ["mcv"] = "fL", ["rdw"] = "%", ["alp"] = "U/L", ["wbc"] = "10⁹/L"
        };

        private static readonly Dictionary<string, string[]> Loinc = new()
        {
            ["albumin"] = new[] { "1751-7", "61151-7", "2862-1", "61152-5" },
            ["creatinine"] = new[] { "2160-0", "38483-4", "14682-9" },
            ["glucose"] = new[] { "2345-7", "1558-6", "2339-0", "41653-7", "14749-6", "14771-0", "15074-8" },
            ["crp"] = new[] { "1988-5", "30522-7", "76485-2", "71426-1", "11039-5" },
            ["lymphocytes"] = new[] { "736-9", "26478-8" },
            ["mcv"] = new[] { "787-2", "30428-7" },
            ["rdw"] = new[] { "788-0", "30385-9" },
            ["alp"] = new[] { "6768-6", "1783-0" },
            ["wbc"] = new[] { "6690-2", "26464-8", "804-5" }
        };
        private static readonly string[] LoincLymphAbs = { "731-0", "26474-7" };
        private static readonly string[] LoincRdwSd = { "21000-5" };

        // Name fallback when LOINC is unavailable (service down or unmatched).
        private static readonly Dictionary<string, Regex> Names = new()
        {
            ["albumin"] = new(@"^(albumin|alb\b|albumina|albumină)(?!.*(urin|micro|globulin|raport|ratio))", RegexOptions.IgnoreCase),
            ["creatinine"] = new(@"^(creatinin|crea\b)(?!.*(urin|clearance|kinaz|kinase))", RegexOptions.IgnoreCase),
            ["glucose"] = new(@"^(glucoz|glucose|glicemi|glu\b)(?!.*(urin|toleran|ogtt|post|hba1c))", RegexOptions.IgnoreCase),
            ["crp"] = new(@"^(crp|pcr|hs-?crp|proteina c reactiv|c-reactive|c reactive)", RegexOptions.IgnoreCase),
            ["lymphocytes"] = new(@"^(procent(ul)? de limfocit|limfocit|lymphocyt|lym)", RegexOptions.IgnoreCase),
            ["mcv"] = new(@"^(mcv|vem|volum (eritrocitar|globular) mediu|mean corpuscular volume)", RegexOptions.IgnoreCase),
            ["rdw"] = new(@"^(rdw|distribu)", RegexOptions.IgnoreCase),
            ["alp"] = new(@"^(alp\b|alkp|fa\b|fal\b|fosfataz[aă] alcalin|alkaline phosphatase)", RegexOptions.IgnoreCase),
            ["wbc"] = new(@"^(wbc|leucocit|leukocyt|leucocyt|globule albe|num[aă]r(ul)? (total )?de leucocit)", RegexOptions.IgnoreCase)
        };

        private static readonly Dictionary<string, (string ro, string en)> Display = new()
        {
            ["albumin"] = ("Albumină", "Albumin"), ["creatinine"] = ("Creatinină", "Creatinine"), ["glucose"] = ("Glucoză", "Glucose"),
            ["crp"] = ("CRP", "CRP"), ["lymphocytes"] = ("Limfocite %", "Lymphocytes %"), ["mcv"] = ("VEM (MCV)", "MCV"),
            ["rdw"] = ("RDW-CV", "RDW-CV"), ["alp"] = ("Fosfatază alcalină", "Alkaline phosphatase"), ["wbc"] = ("Leucocite", "WBC")
        };
        // Text shared by the web report, the PDF and the e-mail.
        public static (string? headline, string? impacts, List<string> notes) Describe(BiologicalAgeResult b, string? lang)
        {
            lang ??= CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            string y = Loc.T("BioAgeYears", lang);
            var notes = new List<string>();
            string? headline = null, impacts = null;
            if (b.Status == "ok" && b.PhenoAge != null)
            {
                var ci = CultureInfo.GetCultureInfo(lang == "en" ? "en-US" : "ro-RO");
                headline = $"{Loc.T("BioAgeChrono", lang)}: {b.ChronologicalAge?.ToString("0.#", ci)} {y}  →  "
                         + $"{Loc.T("BioAgeBio", lang)}: {(b.IsUpperBound ? "≤ " : "")}{b.PhenoAge?.ToString("0.0", ci)} {y}  "
                         + $"({b.DeltaYears?.ToString("+0.0;−0.0;0.0", ci)} {y})";
                if (b.IsUpperBound) notes.Add(Loc.T("BioAgeUpperNote", lang));
                notes.Add(string.IsNullOrWhiteSpace(b.Comment) ? Loc.T("BioAgeFallback", lang) : b.Comment!);
            }
            else if (b.Status == "no_age") notes.Add(Loc.T("BioAgeNoAge", lang));
            else return (null, null, notes); // "missing": rendered by Promo()
            notes.Add(Loc.T("BioAgeDisclaimer", lang));
            return (headline, impacts, notes);
        }

        // Impact table: 9 marker rows (all, even 0,0), reference-person row, total row. Rows add up exactly to the total.
        public static (string[] header, List<string[]> rows, string note)? ImpactTable(BiologicalAgeResult b, string? lang)
        {
            if (b.Status != "ok" || b.PhenoAge == null || b.ChronologicalAge == null || b.DeltaYears == null) return null;
            lang ??= CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var ci = CultureInfo.GetCultureInfo(lang == "en" ? "en-US" : "ro-RO");
            string y = Loc.T("BioAgeYears", lang);
            string Yrs(double v) => $"{v.ToString("+0.0;−0.0;0.0", ci)} {y}";
            var ms = b.Markers.OrderByDescending(m => Math.Abs(m.ImpactYears)).ToList();
            double sum = ms.Sum(m => Math.Round(m.ImpactYears, 1));
            double baseline = Math.Round(b.DeltaYears.Value - sum, 1);
            double absSum = ms.Sum(m => Math.Abs(m.ImpactYears));
            var pcts = ms.Select(m => absSum > 0 ? (int)Math.Round(Math.Abs(m.ImpactYears) / absSum * 100) : 0).ToList();
            if (absSum > 0 && pcts.Count > 0) pcts[0] += 100 - pcts.Sum();
            var rows = ms.Select((m, i) => new[] { MarkerName(m.Key, lang), $"{m.Value.ToString("0.##", ci)} {m.Unit}".Trim(), Yrs(Math.Round(m.ImpactYears, 1)), $"{pcts[i]}%" }).ToList();
            rows.Add(new[] { Loc.T("BioAgeRefRow", lang), "", Yrs(baseline), "" });
            rows.Add(new[] { Loc.T("BioAgeTotalRow", lang), "", Yrs(b.DeltaYears.Value), "" });
            var header = new[] { Loc.T("BioAgeColMarker", lang), Loc.T("BioAgeColValue", lang), Loc.T("BioAgeColYears", lang), Loc.T("BioAgeColWeight", lang) };
            string note = string.Format(Loc.T("BioAgeTableNote", lang), b.ChronologicalAge.Value.ToString("0.#", ci), (b.ChronologicalAge.Value + baseline).ToString("0.0", ci));
            return (header, rows, note);
        }

        public record InsightItem(string Key, string Title, string Years, string Text, string? Gain);
        public record BioInsights(string Encouragement, bool Younger, double Chrono, double Bio,
            string FavTitle, List<InsightItem> Favorable, string AttTitle, List<InsightItem> Attention, string AttNote);

        private static readonly Dictionary<string, string> RefUnit = new()
        {
            ["albumin"] = "g/L", ["creatinine"] = "µmol/L", ["glucose"] = "mmol/L", ["crp"] = "mg/dL", ["lymphocytes"] = "%",
            ["mcv"] = "fL", ["rdw"] = "%", ["alp"] = "U/L", ["wbc"] = "10⁹/L"
        };

        // Structured explanation: encouragement, favourable markers, markers worth attention (+ "what you could gain").
        public static BioInsights? Insights(BiologicalAgeResult b, string? lang)
        {
            if (b.Status != "ok" || b.PhenoAge == null || b.ChronologicalAge == null || b.DeltaYears == null) return null;
            lang ??= CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var ci = CultureInfo.GetCultureInfo(lang == "en" ? "en-US" : "ro-RO");
            string y = Loc.T("BioAgeYears", lang);
            double d = b.DeltaYears.Value;
            string enc = d <= -1 ? string.Format(PhenoAgeTexts.T("younger", lang), Math.Abs(d).ToString("0.0", ci))
                       : d >= 1 ? string.Format(PhenoAgeTexts.T("older", lang), d.ToString("0.0", ci))
                       : PhenoAgeTexts.T("equal", lang);
            var ordered = b.Markers.Select(m => (m, v: Math.Round(m.ImpactYears, 1))).OrderByDescending(x => Math.Abs(x.v)).ToList();
            var fav = ordered.Where(x => x.v <= -0.1).Select(x =>
            {
                var t = PhenoAgeTexts.Marker(x.m.Key, lang);
                return new InsightItem(x.m.Key, t.Title, $"{x.v.ToString("+0.0;−0.0", ci)} {y}", t.Favorable, null);
            }).ToList();
            var att = ordered.Where(x => x.v >= 0.1).Select(x =>
            {
                var t = PhenoAgeTexts.Marker(x.m.Key, lang);
                string refv = $"{Reference[x.m.Key].ToString("0.##", ci)} {RefUnit[x.m.Key]}";
                string gain = string.Format(PhenoAgeTexts.T("gain", lang), refv, x.v.ToString("0.0", ci));
                return new InsightItem(x.m.Key, t.Title, $"{x.v.ToString("+0.0;−0.0", ci)} {y}", t.Attention, gain);
            }).ToList();
            return new BioInsights(enc, d < 0, b.ChronologicalAge.Value, b.PhenoAge.Value,
                PhenoAgeTexts.T("fav", lang), fav, PhenoAgeTexts.T("att", lang), att, PhenoAgeTexts.T("attNote", lang));
        }

        // Scale for the chronological-vs-biological band, rounded to decades around both ages.
        public static (double min, double max) BandScale(double chrono, double bio)
        {
            double min = Math.Max(0, Math.Floor((Math.Min(chrono, bio) - 5) / 10) * 10);
            double max = Math.Ceiling((Math.Max(chrono, bio) + 5) / 10) * 10;
            return (min, max);
        }

        public record BioPromo(string Title, string Lead, string Have, int PresentCount, List<(string Name, bool Present)> Checklist,
            string Need, string Add, string P1, string P2, string P3, List<string> Bullets, string Motto,
            string Small1, string Small2, string Disclaimer, string? RdwNote, string PresentLbl, string MissingLbl, string LabPath, string LabButton);
        public const string PublicSite = "https://www.mymedicalapp.net";

        // Shown when the report lacks one or more of the 9 PhenoAge markers.
        public static BioPromo? Promo(BiologicalAgeResult b, string? lang)
        {
            if (b.Status != "missing") return null;
            lang ??= CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            string T(string k) => PhenoAgeTexts.T(k, lang);
            var list = Keys.Select(k => (MarkerName(k, lang), !b.Missing.Contains(k))).ToList();
            int present = list.Count(x => x.Item2);
            string need = string.Format(T("pNeed"), string.Join(", ", b.Missing.Select(k => MarkerName(k, lang))));
            return new BioPromo(T("pTitle"), T("pLead"), string.Format(T("pHave"), present), present, list, need, T("pAdd"),
                T("p1"), T("p2"), T("p3"), new() { T("b1"), T("b2"), T("b3"), T("b4"), T("b5"), T("b6") }, T("pMotto"),
                T("pSmall1"), T("pSmall2"), T("pDisc"), b.RdwSdOnly ? Loc.T("BioAgeRdwSd", lang) : null, T("pPresent"), T("pMissing"),
                $"/Home/LabSheet?lang={lang}&missing={string.Join(",", b.Missing)}", T("lsButton"));
        }

        public static string MarkerName(string key, string? lang) =>
            Display.TryGetValue(key, out var d) ? (lang == "ro" ? d.ro : d.en) : key;

        private static readonly Regex Num = new(@"-?\d+([.,]\d+)?", RegexOptions.Compiled);

        public static double Compute(IReadOnlyDictionary<string, double> v, double age)
        {
            double xb = -19.907 + 0.0804 * age;
            foreach (var k in Keys)
                xb += Coef[k] * (k == "crp" ? Math.Log(v[k]) : v[k]);
            const double g = 0.0076927;
            double m = 1 - Math.Exp(-Math.Exp(xb) * (Math.Exp(120 * g) - 1) / g);
            return 141.50225 + Math.Log(-0.00553 * Math.Log(1 - m)) / 0.090165;
        }

        /// <summary>Null when fewer than 7 of the 9 markers are present (nothing to show).</summary>
        public static BiologicalAgeResult? Evaluate(InterpretationResult r, int? profileBirthYear)
        {
            var rows = r.KeyResults ?? new();
            var found = new Dictionary<string, BiologicalAgeMarker>();
            var res = new BiologicalAgeResult();
            bool upper = false;

            foreach (var k in Keys)
            {
                if (k == "rdw" && rows.Any(x => IsRdwSd(x) && Names["rdw"].IsMatch(Clean(x.Parameter)))
                    && !rows.Any(x => !IsRdwSd(x) && (Loinc["rdw"].Contains(x.LoincCode) || Names["rdw"].IsMatch(Clean(x.Parameter)))))
                    res.RdwSdOnly = true;
                // First candidate (LOINC first, then name) whose value and unit can be used.
                KeyResult? kr = null; double val = 0; bool censored = false;
                foreach (var c in Candidates(rows, k))
                {
                    if (k == "rdw" && IsRdwSd(c)) continue;
                    if (TryNormalize(k, c, out val, out censored)) { kr = c; break; }
                }
                if (kr == null) continue;
                if (k == "crp" && censored) upper = true;
                found[k] = new BiologicalAgeMarker { Key = k, Parameter = kr.Parameter, ValueRaw = kr.Value, UnitRaw = kr.Unit, Value = Math.Round(val, 3), Unit = FinalUnit[k] };
            }

            // Lymphocytes %: from the absolute count when only that one is given.
            if (!found.ContainsKey("lymphocytes") && found.TryGetValue("wbc", out var w))
            {
                var abs = rows.FirstOrDefault(x => LoincLymphAbs.Contains(x.LoincCode)
                    || (Names["lymphocytes"].IsMatch((x.Parameter ?? "").Trim()) && (x.Unit ?? "").Contains("/")));
                if (abs != null && TryNum(abs.Value, out double a, out _) && w.Value > 0)
                {
                    double aa = a > 100 ? a / 1000 : a;
                    double pct = aa / w.Value * 100;
                    if (pct > 0 && pct < 100)
                        found["lymphocytes"] = new BiologicalAgeMarker { Key = "lymphocytes", Parameter = abs.Parameter, ValueRaw = abs.Value, UnitRaw = abs.Unit, Value = Math.Round(pct, 2), Unit = "%" };
                }
            }

            res.Missing = Keys.Where(k => !found.ContainsKey(k)).ToList();
            res.Markers = Keys.Where(found.ContainsKey).Select(k => found[k]).ToList();
            if (res.Missing.Count > 0) { res.Status = "missing"; return res; }

            var (age, src) = ChronologicalAge(r, profileBirthYear);
            if (age == null) { res.Status = "no_age"; return res; }
            res.ChronologicalAge = Math.Round(age.Value, 1);
            res.AgeSource = src;

            var values = found.ToDictionary(x => x.Key, x => x.Value.Value);
            double pheno = Compute(values, age.Value);
            if (double.IsNaN(pheno) || double.IsInfinity(pheno)) return null;
            res.PhenoAge = Math.Round(pheno, 1);
            res.DeltaYears = Math.Round(pheno - age.Value, 1);
            res.IsUpperBound = upper;

            double total = 0;
            foreach (var m in res.Markers)
            {
                var alt = new Dictionary<string, double>(values) { [m.Key] = Reference[m.Key] };
                m.ImpactYears = Math.Round(pheno - Compute(alt, age.Value), 2);
                total += Math.Abs(pheno - Compute(alt, age.Value));
            }
            foreach (var m in res.Markers)
            {
                var alt = new Dictionary<string, double>(values) { [m.Key] = Reference[m.Key] };
                m.ImpactPct = total > 0 ? Math.Round(Math.Abs(pheno - Compute(alt, age.Value)) / total * 100) : 0;
            }
            return res;
        }

        private static IEnumerable<KeyResult> Candidates(List<KeyResult> rows, string k) =>
            rows.Where(x => !string.IsNullOrWhiteSpace(x.Value) && Loinc[k].Contains(x.LoincCode?.Trim()))
                .Concat(rows.Where(x => !string.IsNullOrWhiteSpace(x.Value)
                    && Names[k].IsMatch(Clean(x.Parameter))
                    && (k != "lymphocytes" || IsPercent(x.Unit, x.Value))));

        private static string Clean(string? p) =>
            Regex.Replace((p ?? "").Trim(), @"^\s*\d+\s*[.)]\s*", "").Trim();

        private static bool IsPercent(string? unit, string? value) =>
            (unit ?? "").Contains('%') || (string.IsNullOrWhiteSpace(unit) && TryNum(value, out double v, out _) && v <= 1);

        private static bool IsRdwSd(KeyResult kr) =>
            LoincRdwSd.Contains(kr.LoincCode) || (kr.Parameter ?? "").Contains("SD", StringComparison.OrdinalIgnoreCase)
            || (kr.Unit ?? "").Trim().Equals("fL", StringComparison.OrdinalIgnoreCase);

        private static bool TryNum(string? raw, out double v, out bool censored)
        {
            v = 0; censored = false;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            censored = Regex.IsMatch(raw, @"^\s*(<|≤)");
            var m = Num.Match(raw);
            return m.Success && double.TryParse(m.Value.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out v);
        }

        // Unit normalisation (tables agreed with the product owner).
        public static bool TryNormalize(string k, KeyResult kr, out double val, out bool censored)
        {
            val = 0;
            if (!TryNum(kr.Value, out double v, out censored) || v <= 0) return false;
            string u = (kr.Unit ?? "").Trim().ToLowerInvariant().Replace(" ", "").Replace("μ", "µ").Replace("³", "3").Replace("⁹", "9");
            switch (k)
            {
                case "albumin":
                    val = u.StartsWith("g/dl") ? v * 10 : u.StartsWith("mg/dl") ? v / 100 : u.StartsWith("g/l") ? v : v < 10 ? v * 10 : v;
                    return val is > 10 and < 70;
                case "creatinine":
                    val = u.StartsWith("mg/dl") ? v * 88.4 : u.StartsWith("mg/l") ? v * 8.84 : u.Contains("mol/l") && u.StartsWith("µ") ? v : u.StartsWith("umol") ? v : v < 20 ? v * 88.4 : v;
                    return val is > 10 and < 2000;
                case "glucose":
                    val = u.StartsWith("mg/dl") ? v / 18.0182 : u.StartsWith("g/l") ? v * 1000 / 18.0182 : u.StartsWith("mmol") ? v : v > 30 ? v / 18.0182 : v;
                    return val is > 1 and < 40;
                case "crp":
                    val = u.StartsWith("mg/dl") ? v : v / 10; // mg/L, µg/mL (or no unit, mg/L by default)
                    return val is > 0 and < 100;
                case "lymphocytes":
                    val = !u.Contains('%') && v <= 1 ? v * 100 : v;
                    return val is > 0 and < 100;
                case "mcv":
                    val = v; return val is > 40 and < 160;
                case "rdw":
                    val = !u.Contains('%') && v <= 1 ? v * 100 : v;
                    return val is > 5 and < 40;
                case "alp":
                    val = u.Contains("kat") ? v * 60 : v; return val is > 5 and < 3000;
                case "wbc":
                    val = (u.Contains("/µl") || u.Contains("/ul") || u.Contains("/mm3")) && !u.Contains("10") && v > 300 ? v / 1000 : v;
                    return val is > 0.3 and < 300;
            }
            return false;
        }

        private static (double?, string?) ChronologicalAge(InterpretationResult r, int? birthYear)
        {
            var pi = r.PatientInfo;
            var m = Regex.Match(pi?.Age ?? "", @"\d{1,3}");
            if (m.Success && int.TryParse(m.Value, out int a) && a is >= 18 and <= 110) return (a, "bulletin");
            if (birthYear is > 1900)
            {
                int year = DateTime.UtcNow.Year;
                var y = Regex.Match(pi?.DateTaken ?? "", @"(19|20)\d{2}");
                if (y.Success) year = int.Parse(y.Value);
                int age = year - birthYear.Value;
                if (age is >= 18 and <= 110) return (age, "profile");
            }
            return (null, null);
        }
    }
}
