using System.Text.Json.Serialization;

namespace MedicalApp.Models
{
    // PhenoAge (Levine 2018) block saved inside the interpretation JSON.
    public class BiologicalAgeResult
    {
        // "ok" = computed, "missing" = 1-2 markers missing, "no_age" = all markers but no chronological age.
        [JsonPropertyName("status")] public string Status { get; set; } = "ok";
        [JsonPropertyName("method")] public string Method { get; set; } = "PhenoAge (Levine 2018)";
        [JsonPropertyName("chronological_age")] public double? ChronologicalAge { get; set; }
        [JsonPropertyName("age_source")] public string? AgeSource { get; set; }
        [JsonPropertyName("pheno_age")] public double? PhenoAge { get; set; }
        [JsonPropertyName("delta_years")] public double? DeltaYears { get; set; }
        // CRP below the quantification limit: the result is an upper bound ("<=").
        [JsonPropertyName("is_upper_bound")] public bool IsUpperBound { get; set; }
        [JsonPropertyName("markers")] public List<BiologicalAgeMarker> Markers { get; set; } = new();
        // Marker keys (albumin, creatinine, ...) that are missing or unusable.
        [JsonPropertyName("missing")] public List<string> Missing { get; set; } = new();
        [JsonPropertyName("rdw_sd_only")] public bool RdwSdOnly { get; set; }
        [JsonPropertyName("comment")] public string? Comment { get; set; }
    }

    public class BiologicalAgeMarker
    {
        [JsonPropertyName("key")] public string Key { get; set; } = "";
        [JsonPropertyName("parameter")] public string? Parameter { get; set; }
        [JsonPropertyName("value_raw")] public string? ValueRaw { get; set; }
        [JsonPropertyName("unit_raw")] public string? UnitRaw { get; set; }
        [JsonPropertyName("value")] public double Value { get; set; }
        [JsonPropertyName("unit")] public string Unit { get; set; } = "";
        [JsonPropertyName("impact_years")] public double ImpactYears { get; set; }
        [JsonPropertyName("impact_pct")] public double ImpactPct { get; set; }
    }
}
