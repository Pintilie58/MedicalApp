using System.ComponentModel.DataAnnotations;

namespace MedicalApp.Models
{
    /// <summary>
    /// One row per referred user whose FIRST purchase was settled (unique on ReferredEmail,
    /// so a friend can never produce two rewards). Status tells whether the bonus was granted.
    /// </summary>
    public class ReferralReward
    {
        public const string StatusGranted = "granted";
        public const string StatusBlockedSameCard = "blocked_same_card";

        public int Id { get; set; }

        [Required, StringLength(200)]
        public string ReferrerEmail { get; set; } = string.Empty;

        [Required, StringLength(200)]
        public string ReferredEmail { get; set; } = string.Empty;

        [StringLength(50)]
        public string? PackageKey { get; set; }

        public decimal AmountEur { get; set; }

        public int CreditsPurchased { get; set; }

        public int BonusCredits { get; set; }

        [Required, StringLength(30)]
        public string Status { get; set; } = StatusGranted;

        [StringLength(120)]
        public string? ProviderReference { get; set; }

        [StringLength(64)]
        public string? CardFingerprint { get; set; }

        public DateTime CreatedAt { get; set; } = DateTime.UtcNow;
    }
}
