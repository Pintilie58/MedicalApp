using System.ComponentModel.DataAnnotations;

namespace MedicalApp.Models
{
    public class User
    {
        [Key]
        [Required]
        [EmailAddress]
        [StringLength(200)]
        public string Email { get; set; } = string.Empty;

        [Required]
        [StringLength(255)]
        public string Parola { get; set; } = string.Empty; // hashed cu BCrypt

        public int Credite { get; set; } = 0;

        public DateTime DataC { get; set; } = DateTime.UtcNow;

        public int CreditConsum { get; set; } = 0;

        public int CreditRest { get; set; } = 0;

        // Password reset fields (nullable)
        [StringLength(128)]
        public string? PasswordResetToken { get; set; }

        public DateTime? PasswordResetTokenExpiry { get; set; }

        // ----- Admin dashboard / tracking fields (added Feb 2026) -----

        /// <summary>Total amount spent by the user in EUR (sum of successful purchases).</summary>
        public decimal TotalPaid { get; set; } = 0m;

        /// <summary>Timestamp of the user's last successful login.</summary>
        public DateTime? LastLoginAt { get; set; }

        /// <summary>When true the user cannot log in (admin can block abusive accounts).</summary>
        public bool IsBlocked { get; set; } = false;

        /// <summary>When true the user has admin dashboard access.</summary>
        public bool IsAdmin { get; set; } = false;

        // ----- CAM module (Clinici de Analize Medicale) -----
        /// <summary>
        /// Type of account: "Individual" (default, regular B2C user),
        /// "Clinic" (B2B medical analysis laboratory) or "Cabinet"
        /// (Cabinet Medical / family doctor's practice, June 2026). Set at
        /// registration and never changed afterwards. Drives navigation,
        /// dashboard, available credit packages, the profile cap and access to
        /// the /CAM/* area. See <see cref="Services.AccountTypes"/>.
        /// </summary>
        [StringLength(20)]
        public string UserType { get; set; } = "Individual";

        /// <summary>
        /// Name of the medical practice, for "Cabinet" accounts only
        /// ("DR. Ionescu Felicia — Medic de familie"). NULL for every other
        /// account type. Clinics keep their data in the Clinics table instead,
        /// because CAM needs a city, an address and its own folders; a cabinet
        /// needs nothing but a name.
        /// </summary>
        [StringLength(150)]
        public string? CabinetName { get; set; }

        // ----- Bonus credits tracking (separate from paid credits) -----

        /// <summary>Total bonus credits the user has ever received (promo codes, gifts).</summary>
        public int BonusCredits { get; set; } = 0;

        /// <summary>Bonus credits consumed so far. Bonus credits are consumed FIRST.</summary>
        public int BonusCreditsConsumed { get; set; } = 0;

        // ----- Archive premium features (P1.5.5 compare, P1.8 charts, exports) -----
        // Viewing the archive list and downloading a PDF stay FREE forever
        // (user's right to their own paid medical data).
        // Premium archive features are free for 3 years after registration.
        // After that, the user pays 1 credit for every 3 premium feature uses
        // (cumulative counter: uses 1,2,3 are free; use 4 consumes 1 credit and
        // the counter resets to 1; uses 5,6 free; use 7 consumes 1 credit; etc.).

        /// <summary>Date after which premium archive features become billable.
        /// NULL = not initialized yet (treated as already expired).</summary>
        public DateTime? FreeArchiveUntil { get; set; }

        /// <summary>Cumulative counter of premium archive feature uses in the current
        /// 3-use cycle. Resets to 0 after a credit is consumed (or stays 0 during the
        /// free period).</summary>
        public int ArchivePremiumCounter { get; set; } = 0;

        /// <summary>
        /// UI language (2-letter ISO, e.g. "ro") the account was registered with.
        /// Null for accounts created before this column existed — they are reported as "unknown".
        /// </summary>
        [StringLength(5)]
        public string? RegistrationLanguage { get; set; }

        // ----- Referral program (Dec 2026) -----

        /// <summary>The user's own unique invite code (e.g. MA7K9X2).</summary>
        [StringLength(12)]
        public string? ReferralCode { get; set; }

        /// <summary>Who invited this user (set once, at registration).</summary>
        [StringLength(200)]
        public string? ReferredByEmail { get; set; }

        /// <summary>When the one-time friend discount was consumed (first purchase).</summary>
        public DateTime? ReferralDiscountUsedAt { get; set; }

        /// <summary>When the one-time "your 25% is waiting" reminder was sent (7 days after sign-up).</summary>
        public DateTime? ReferralReminderSentAt { get; set; }

        // ----- Computed (NOT mapped to DB) -----

        /// <summary>Bonus credits still available.</summary>
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public int BonusCreditsRemaining => BonusCredits - BonusCreditsConsumed;

        /// <summary>Total credits the user can still spend (paid + bonus remaining).</summary>
        [System.ComponentModel.DataAnnotations.Schema.NotMapped]
        public int TotalAvailableCredits => CreditRest + BonusCreditsRemaining;
    }
}
