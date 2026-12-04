namespace MedicalApp.Models
{
    // Admin override for one of the built-in credit packages (missing row = default values from code).
    public class CreditPackageSetting
    {
        public int Id { get; set; }
        public string PackageKey { get; set; } = string.Empty;
        public decimal PriceEur { get; set; }
        public int Credits { get; set; }
        public bool IsActive { get; set; } = true;
        public DateTime UpdatedAt { get; set; }
        public string? UpdatedBy { get; set; }
    }
}
