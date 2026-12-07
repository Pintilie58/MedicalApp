using System.ComponentModel.DataAnnotations;

namespace MedicalApp.Models
{
    /// <summary>
    /// Admin overrides for the Gemini models (single row, Id = 1). Null = use the value from appsettings.
    /// Empty string for a fallback = "no fallback".
    /// </summary>
    public class AiModelSetting
    {
        public int Id { get; set; }

        [StringLength(80)] public string? MainModel { get; set; }
        [StringLength(80)] public string? FallbackModel { get; set; }
        [StringLength(80)] public string? SecondaryFallbackModel { get; set; }

        /// <summary>Comma-separated model ids that must never be used.</summary>
        [StringLength(1000)] public string? BlockedModels { get; set; }

        /// <summary>null = implicit (not sent), or minimal | low | medium | high.</summary>
        [StringLength(10)] public string? ThinkingLevel { get; set; }

        public int? TimeoutSeconds { get; set; }

        public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
        [StringLength(200)] public string? UpdatedBy { get; set; }
    }

    /// <summary>Previous variants of the AI settings, shown in Admin and restorable.</summary>
    public class AiModelSettingHistory
    {
        public int Id { get; set; }
        public DateTime ChangedAt { get; set; } = DateTime.UtcNow;
        [StringLength(200)] public string? ChangedBy { get; set; }
        [StringLength(40)] public string Action { get; set; } = "save";

        [StringLength(80)] public string? MainModel { get; set; }
        [StringLength(80)] public string? FallbackModel { get; set; }
        [StringLength(80)] public string? SecondaryFallbackModel { get; set; }
        [StringLength(1000)] public string? BlockedModels { get; set; }
        [StringLength(10)] public string? ThinkingLevel { get; set; }
        public int? TimeoutSeconds { get; set; }
    }
}
