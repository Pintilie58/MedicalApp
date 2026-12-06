using System.Net;
using MedicalApp.Data;
using Microsoft.EntityFrameworkCore;

namespace MedicalApp.Services
{
    /// <summary>
    /// Once per hour: friends who signed up with an invite ≥ 7 days ago and have not bought yet
    /// get ONE reminder that their 25% discount is still waiting. Claimed atomically per user,
    /// so several app instances never send twice.
    /// </summary>
    public class ReferralReminderService : BackgroundService
    {
        public static readonly TimeSpan Delay = TimeSpan.FromDays(7);
        private static readonly TimeSpan MaxAge = TimeSpan.FromDays(60);

        private readonly IServiceScopeFactory _scopeFactory;
        private readonly SingletonLeaseService _lease;
        private readonly IConfiguration _config;
        private readonly ILogger<ReferralReminderService> _logger;

        public ReferralReminderService(IServiceScopeFactory scopeFactory, SingletonLeaseService lease,
            IConfiguration config, ILogger<ReferralReminderService> logger)
        {
            _scopeFactory = scopeFactory;
            _lease = lease;
            _config = config;
            _logger = logger;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            try { await Task.Delay(TimeSpan.FromMinutes(2), stoppingToken); }
            catch (OperationCanceledException) { return; }

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (await _lease.TryAcquireAsync("referral-reminder", TimeSpan.FromMinutes(30), stoppingToken))
                    {
                        using var scope = _scopeFactory.CreateScope();
                        await RunOnceAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(),
                            scope.ServiceProvider.GetRequiredService<IEmailService>(), DateTime.UtcNow, stoppingToken);
                    }
                }
                catch (Exception ex) { _logger.LogError(ex, "ReferralReminderService round failed."); }

                try { await Task.Delay(TimeSpan.FromHours(1), stoppingToken); }
                catch (OperationCanceledException) { break; }
            }
        }

        public async Task<int> RunOnceAsync(AppDbContext db, IEmailService email, DateTime nowUtc, CancellationToken ct = default)
        {
            var dueBefore = nowUtc - Delay;
            var notOlder = nowUtc - MaxAge;
            var due = await db.Users.AsNoTracking()
                .Where(u => u.ReferredByEmail != null && u.ReferralDiscountUsedAt == null && u.ReferralReminderSentAt == null
                            && u.DataC <= dueBefore && u.DataC >= notOlder
                            && !db.Purchases.Any(p => p.UserEmail == u.Email))
                .OrderBy(u => u.DataC).Take(50)
                .Select(u => new { u.Email, u.RegistrationLanguage })
                .ToListAsync(ct);

            var baseUrl = (_config["Referral:PublicBaseUrl"] ?? "").TrimEnd('/');
            var sent = 0;
            foreach (var u in due)
            {
                // Claim first: only the instance that flips NULL → now sends the e-mail.
                var claimed = await db.Users
                    .Where(x => x.Email == u.Email && x.ReferralReminderSentAt == null)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.ReferralReminderSentAt, nowUtc), ct);
                if (claimed != 1) continue;
                try
                {
                    var lang = u.RegistrationLanguage;
                    await email.SendEmailAsync(u.Email,
                        string.Format(Loc.T("RefRemindSubject", lang), ReferralService.FriendDiscountPercent),
                        BuildBody(lang, baseUrl));
                    sent++;
                }
                catch (Exception ex) { _logger.LogWarning(ex, "Referral reminder to {Email} failed (not retried).", u.Email); }
            }
            if (sent > 0) _logger.LogInformation("Referral reminders sent: {Count}.", sent);
            return sent;
        }

        public static string BuildBody(string? lang, string baseUrl)
        {
            var pct = ReferralService.FriendDiscountPercent;
            string E(string s) => WebUtility.HtmlEncode(s);
            var feats = string.Join("", Enumerable.Range(1, ReferralInvite.FeatureCount)
                .Select(i => $"<li style=\"margin:3px 0\">&#9989; {E(Loc.T("RefFeat" + i, lang))}</li>"));
            var cta = string.IsNullOrEmpty(baseUrl) ? "" :
                $"<p style=\"margin:22px 0\"><a href=\"{baseUrl}/Credits/Buy\" style=\"background:#F4B63F;color:#1f2d24;padding:12px 24px;border-radius:999px;text-decoration:none;font-weight:bold\">{E(Loc.T("RefRemindCta", lang))}</a></p>";
            return $@"<div style=""font-family:Arial,sans-serif;max-width:560px;color:#1f2d24"">
<h2 style=""color:#2E7D4F"">{E(string.Format(Loc.T("RefRemindTitle", lang), pct))}</h2>
<p>{E(string.Format(Loc.T("RefRemindBody", lang), pct))}</p>
<p style=""font-size:40px;font-weight:800;color:#2E7D4F;margin:8px 0"">&minus;{pct}%</p>
<p style=""margin:0 0 6px;font-weight:bold"">{E(Loc.T("RefImgWhat", lang))}</p>
<ul style=""list-style:none;padding:0;margin:0"">{feats}</ul>{cta}
<p style=""font-size:12px;color:#6B7B70"">{E(Loc.T("RefRemindOnce", lang))}<br/>MyMedicalApp.NET</p></div>";
        }
    }
}
