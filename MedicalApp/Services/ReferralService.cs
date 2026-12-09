using System.Security.Cryptography;
using MedicalApp.Data;
using MedicalApp.Models;
using Microsoft.EntityFrameworkCore;

namespace MedicalApp.Services
{
    public sealed record ReferralFriend(string Email, DateTime RegisteredAt, string? PackageKey, decimal AmountEur,
        int CreditsPurchased, int BonusCredits, string? Status, DateTime? PaidAt);

    public sealed record ReferralSummary(string Email, string UserType, string? Code, int Registered, int Paid,
        int BonusEarned, int Blocked, IReadOnlyList<ReferralFriend> Friends)
    {
        /// <summary>Paying friends that count for the financial bonus (same-card purchases excluded).</summary>
        public int Granted => Friends.Count(f => f.Status == ReferralReward.StatusGranted);
    }

    /// <summary>
    /// Double-sided referral program: the friend gets 25% off the FIRST package (once, never stacked
    /// with an Admin discount — the better one wins); the referrer gets 25% of the friend's credits as
    /// bonus (min 1, max 20), once per friend, only after a real payment and never for the same card.
    /// </summary>
    public class ReferralService
    {
        public const int FriendDiscountPercent = 25;
        public const int BonusPercent = 25;
        public const int BonusMin = 1;
        public const int BonusMax = 20;
        /// <summary>More than this many paying friends ⇒ financial bonus from MyMedicalApp (handled manually by Admin).</summary>
        public const int FinancialBonusFriends = 10;
        public const string CookieName = "mm_ref";
        private const string Alphabet = "23456789ABCDEFGHJKMNPQRSTUVWXYZ";

        private readonly AppDbContext _db;
        private readonly IEmailService _email;
        private readonly StripePaymentService _stripe;
        private readonly ILogger<ReferralService> _logger;

        public ReferralService(AppDbContext db, IEmailService email, StripePaymentService stripe, ILogger<ReferralService> logger)
        {
            _db = db;
            _email = email;
            _stripe = stripe;
            _logger = logger;
        }

        public static int BonusFor(int creditsPurchased) =>
            Math.Clamp((int)Math.Round(creditsPurchased * BonusPercent / 100m, MidpointRounding.AwayFromZero), BonusMin, BonusMax);

        public static string Normalize(string? code) => (code ?? "").Trim().ToUpperInvariant();

        private static string NewCode() =>
            "MA" + new string(Enumerable.Range(0, 5).Select(_ => Alphabet[RandomNumberGenerator.GetInt32(Alphabet.Length)]).ToArray());

        /// <summary>Gives the user a unique code if they have none yet (tracked entity; caller saves).</summary>
        public async Task<string> AssignCodeAsync(User user, CancellationToken ct = default)
        {
            if (!string.IsNullOrEmpty(user.ReferralCode)) return user.ReferralCode;
            string code;
            do code = NewCode();
            while (await _db.Users.AnyAsync(u => u.ReferralCode == code, ct)
                   || _db.Users.Local.Any(u => u.ReferralCode == code));
            user.ReferralCode = code;
            return code;
        }

        public async Task<string> EnsureCodeAsync(string email, CancellationToken ct = default)
        {
            var user = await _db.Users.FirstAsync(u => u.Email == email, ct);
            if (!string.IsNullOrEmpty(user.ReferralCode)) return user.ReferralCode;
            var code = await AssignCodeAsync(user, ct);
            await _db.SaveChangesAsync(ct);
            return code;
        }

        /// <summary>Startup: existing users without a code get one (idempotent).</summary>
        public async Task<int> BackfillCodesAsync(CancellationToken ct = default)
        {
            var users = await _db.Users.Where(u => u.ReferralCode == null).ToListAsync(ct);
            foreach (var u in users) await AssignCodeAsync(u, ct);
            if (users.Count > 0) await _db.SaveChangesAsync(ct);
            return users.Count;
        }

        /// <summary>Startup: drop rewards whose friend no longer exists or belongs to an earlier, deleted account with the same e-mail.</summary>
        public Task<int> CleanupOrphanRewardsAsync(CancellationToken ct = default) =>
            _db.ReferralRewards.Where(r => !_db.Users.Any(u => u.Email == r.ReferredEmail && u.DataC <= r.CreatedAt))
                .ExecuteDeleteAsync(ct);

        public Task<User?> FindOwnerAsync(string? code, CancellationToken ct = default)
        {
            var c = Normalize(code);
            if (c.Length < 5 || c.Length > 12) return Task.FromResult<User?>(null);
            return _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.ReferralCode == c && !u.IsBlocked, ct);
        }

        /// <summary>The friend discount is available only before the user's first purchase, once.</summary>
        public async Task<bool> HasFriendDiscountAsync(User? user, CancellationToken ct = default) =>
            user != null && user.ReferredByEmail != null && user.ReferralDiscountUsedAt == null
            && !await _db.Purchases.AnyAsync(p => p.UserEmail == user.Email, ct);

        /// <summary>Best price for this user: Admin discount or friend discount, never both.</summary>
        public static CreditPackage ApplyFriendDiscount(CreditPackage current)
        {
            var basePkg = CreditPackages.GetByKey(current.Key) ?? current;
            var friend = PromotionService.Discount(basePkg, FriendDiscountPercent) with { IsReferral = true };
            return friend.PriceEur < current.PriceEur ? friend : current;
        }

        public async Task<IReadOnlyList<CreditPackage>> PriceForAsync(User? user, IReadOnlyList<CreditPackage> packages, CancellationToken ct = default) =>
            await HasFriendDiscountAsync(user, ct) ? packages.Select(ApplyFriendDiscount).ToList() : packages;

        public async Task<CreditPackage?> PriceForAsync(User? user, CreditPackage? package, CancellationToken ct = default) =>
            package != null && await HasFriendDiscountAsync(user, ct) ? ApplyFriendDiscount(package) : package;

        /// <summary>
        /// Called once per settled FIRST purchase of a referred user. Consumes the friend discount and
        /// rewards the referrer. Never throws to the caller's payment flow.
        /// </summary>
        public async Task ProcessFirstPurchaseAsync(User buyer, CreditPackage package, decimal amountEur,
            string paymentMethod, string? providerReference, string? baseUrl)
        {
            if (buyer.ReferredByEmail == null || buyer.ReferralDiscountUsedAt != null) return;
            buyer.ReferralDiscountUsedAt = DateTime.UtcNow;

            var referrer = await _db.Users.FirstOrDefaultAsync(u => u.Email == buyer.ReferredByEmail);
            if (referrer == null || await _db.ReferralRewards.AnyAsync(r => r.ReferredEmail == buyer.Email))
            {
                await _db.SaveChangesAsync();
                return;
            }

            string? fingerprint = null;
            bool sameCard = false;
            if (paymentMethod == "stripe" && providerReference != null && providerReference.StartsWith("pi_"))
            {
                fingerprint = await _stripe.GetCardFingerprintAsync(providerReference);
                if (fingerprint != null)
                {
                    var referrerIntents = await _db.PaymentTransactions.AsNoTracking()
                        .Where(t => t.UserEmail == referrer.Email && t.Status == PaymentTransaction.StatusPaid && t.PaymentIntentId != null)
                        .OrderByDescending(t => t.PaidAt).Take(10).Select(t => t.PaymentIntentId!).ToListAsync();
                    foreach (var pi in referrerIntents)
                        if (await _stripe.GetCardFingerprintAsync(pi) == fingerprint) { sameCard = true; break; }
                }
            }

            var bonus = sameCard ? 0 : BonusFor(package.Credits);
            _db.ReferralRewards.Add(new ReferralReward
            {
                ReferrerEmail = referrer.Email,
                ReferredEmail = buyer.Email,
                PackageKey = package.Key,
                AmountEur = amountEur,
                CreditsPurchased = package.Credits,
                BonusCredits = bonus,
                Status = sameCard ? ReferralReward.StatusBlockedSameCard : ReferralReward.StatusGranted,
                ProviderReference = providerReference,
                CardFingerprint = fingerprint,
                CreatedAt = DateTime.UtcNow
            });
            referrer.BonusCredits += bonus;

            try { await _db.SaveChangesAsync(); }
            catch (DbUpdateException ex)
            {
                // Unique index on ReferredEmail: another request already rewarded this friend.
                _logger.LogInformation(ex, "Referral: reward for {Friend} already recorded — skipping duplicate.", buyer.Email);
                return;
            }

            _logger.LogInformation("Referral: {Friend} first purchase {Package} → {Referrer} +{Bonus} bonus ({Status}).",
                buyer.Email, package.Key, referrer.Email, bonus, sameCard ? "blocked same card" : "granted");

            if (bonus > 0)
            {
                try { await SendRewardEmailAsync(referrer, buyer.Email, package, bonus, baseUrl); }
                catch (Exception ex) { _logger.LogWarning(ex, "Referral reward e-mail to {Referrer} failed.", referrer.Email); }
            }
        }

        private Task SendRewardEmailAsync(User referrer, string friendEmail, CreditPackage package, int bonus, string? baseUrl)
        {
            var lang = referrer.RegistrationLanguage;
            var link = string.IsNullOrEmpty(baseUrl) ? "" :
                $"<p style=\"margin:20px 0\"><a href=\"{baseUrl}/Account/Dashboard\" style=\"background:#2E7D4F;color:#fff;padding:10px 20px;border-radius:22px;text-decoration:none;font-weight:bold\">{Loc.T("RefEmailCta", lang)}</a></p>";
            var body = $@"<div style=""font-family:Arial,sans-serif;max-width:560px;color:#1f2d24"">
<h2 style=""color:#2E7D4F"">{Loc.T("RefEmailTitle", lang)}</h2>
<p>{string.Format(Loc.T("RefEmailBody", lang), System.Net.WebUtility.HtmlEncode(friendEmail), Loc.T(package.NameKey, lang), package.Credits, bonus)}</p>
<p style=""font-size:22px;font-weight:bold;color:#2E7D4F"">+{bonus} {Loc.T("RefEmailCredits", lang)}</p>
<p>{Loc.T("RefEmailKeepGoing", lang)}</p>{link}
<p style=""font-size:12px;color:#6B7B70"">MyMedicalApp.NET</p></div>";
            return _email.SendEmailAsync(referrer.Email, string.Format(Loc.T("RefEmailSubject", lang), bonus), body);
        }

        public async Task<ReferralSummary> GetSummaryAsync(string email, CancellationToken ct = default)
        {
            var user = await _db.Users.AsNoTracking().FirstAsync(u => u.Email == email, ct);
            var all = await BuildSummariesAsync(new[] { email }, ct);
            return all.FirstOrDefault() ?? new ReferralSummary(email, user.UserType, user.ReferralCode, 0, 0, 0, 0, Array.Empty<ReferralFriend>());
        }

        /// <summary>Admin view: every user who invited at least one friend.</summary>
        public async Task<IReadOnlyList<ReferralSummary>> GetAllSummariesAsync(CancellationToken ct = default)
        {
            var referrers = await _db.Users.AsNoTracking().Where(u => u.ReferredByEmail != null)
                .Select(u => u.ReferredByEmail!).Distinct().ToListAsync(ct);
            return (await BuildSummariesAsync(referrers, ct))
                .OrderByDescending(s => s.Paid).ThenByDescending(s => s.Registered).ToList();
        }

        private async Task<List<ReferralSummary>> BuildSummariesAsync(IReadOnlyCollection<string> referrerEmails, CancellationToken ct)
        {
            var owners = await _db.Users.AsNoTracking().Where(u => referrerEmails.Contains(u.Email))
                .Select(u => new { u.Email, u.UserType, u.ReferralCode }).ToListAsync(ct);
            var friends = await _db.Users.AsNoTracking().Where(u => u.ReferredByEmail != null && referrerEmails.Contains(u.ReferredByEmail))
                .Select(u => new { u.Email, u.DataC, Ref = u.ReferredByEmail! }).ToListAsync(ct);
            var rewards = await _db.ReferralRewards.AsNoTracking().Where(r => referrerEmails.Contains(r.ReferrerEmail)).ToListAsync(ct);

            return owners.Select(o =>
            {
                var list = friends.Where(f => f.Ref == o.Email).OrderByDescending(f => f.DataC).Select(f =>
                {
                    var r = rewards.FirstOrDefault(x => x.ReferredEmail == f.Email);
                    return new ReferralFriend(f.Email, f.DataC, r?.PackageKey, r?.AmountEur ?? 0, r?.CreditsPurchased ?? 0,
                        r?.BonusCredits ?? 0, r?.Status, r?.CreatedAt);
                }).ToList();
                return new ReferralSummary(o.Email, o.UserType, o.ReferralCode, list.Count,
                    list.Count(f => f.Status != null), list.Sum(f => f.BonusCredits),
                    list.Count(f => f.Status == ReferralReward.StatusBlockedSameCard), list);
            }).ToList();
        }
    }
}
