using MedicalApp.Services;
using Microsoft.AspNetCore.Mvc;

namespace MedicalApp.Controllers
{
    public class ReferralController : Controller
    {
        private readonly ReferralService _referrals;
        private readonly IEmailService _email;
        private readonly ILogger<ReferralController> _logger;

        public ReferralController(ReferralService referrals, IEmailService email, ILogger<ReferralController> logger)
        {
            _referrals = referrals;
            _email = email;
            _logger = logger;
        }

        private string LinkFor(string code) => $"{Request.Scheme}://{Request.Host}/r/{code}";

        // Sends the ready-to-forward invitation (HTML + PNG card) to the signed-in user's own address.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> EmailMe()
        {
            var email = HttpContext.Session.GetString("UserEmail");
            if (string.IsNullOrEmpty(email)) return Unauthorized();
            var last = HttpContext.Session.GetString("RefMailAt");
            if (last != null && DateTime.UtcNow - DateTime.Parse(last, null, System.Globalization.DateTimeStyles.RoundtripKind) < TimeSpan.FromSeconds(60))
                return Json(new { ok = false, message = Loc.T("RefEmailMeWait") });

            var code = await _referrals.EnsureCodeAsync(email);
            var link = LinkFor(code);
            try
            {
                await _email.SendEmailAsync(email, Loc.T("RefShareSubject"),
                    ReferralInvite.EmailHtml(link, code), ReferralInvite.FullText(link, code));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Referral invite e-mail to {Email} failed.", email);
                return Json(new { ok = false, message = Loc.T("RefLoadError") });
            }
            HttpContext.Session.SetString("RefMailAt", DateTime.UtcNow.ToString("O"));
            return Json(new { ok = true, message = string.Format(Loc.T("RefEmailMeSent"), email) });
        }

        // Downloadable PNG invitation card (with QR code) in the user's UI language.
        [HttpGet]
        public async Task<IActionResult> Invitation()
        {
            var email = HttpContext.Session.GetString("UserEmail");
            if (string.IsNullOrEmpty(email)) return Unauthorized();
            var code = await _referrals.EnsureCodeAsync(email);
            return File(ReferralInvite.ImagePng(LinkFor(code), code), "image/png", $"Invitatie-MyMedicalApp-{code}.png");
        }

        // Public invite link: mymedicalapp.net/r/MA7K9X2 — remembers the code for 30 days.
        [HttpGet("r/{code}")]
        public async Task<IActionResult> Join(string code)
        {
            var owner = await _referrals.FindOwnerAsync(code);
            ViewData["Valid"] = owner != null;
            ViewData["Code"] = owner?.ReferralCode;
            ViewData["Audience"] = AccountTypes.Normalize(owner?.UserType);
            ViewData["LoggedIn"] = !string.IsNullOrEmpty(HttpContext.Session.GetString("UserEmail"));
            if (owner != null)
            {
                Response.Cookies.Append(ReferralService.CookieName, owner.ReferralCode!, new CookieOptions
                {
                    Expires = DateTimeOffset.UtcNow.AddDays(30),
                    HttpOnly = true,
                    Secure = Request.IsHttps,
                    SameSite = SameSiteMode.Lax,
                    IsEssential = true
                });
            }
            return View();
        }

        // Data for the "Promote & earn" modal of the signed-in user.
        [HttpGet]
        public async Task<IActionResult> My()
        {
            var email = HttpContext.Session.GetString("UserEmail");
            if (string.IsNullOrEmpty(email)) return Unauthorized();
            var code = await _referrals.EnsureCodeAsync(email);
            var s = await _referrals.GetSummaryAsync(email);
            return Json(new
            {
                code,
                link = LinkFor(code),
                text = ReferralInvite.FullText(LinkFor(code), code),
                registered = s.Registered,
                paid = s.Paid,
                bonus = s.BonusEarned,
                granted = s.Granted,
                goal = ReferralService.FinancialBonusFriends + 1,
                friends = s.Friends.Select(f => new
                {
                    email = f.Email,
                    registered = f.RegisteredAt.ToString("dd.MM.yyyy"),
                    package = f.PackageKey == null ? null : Loc.T(CreditPackages.GetByKey(f.PackageKey)?.NameKey ?? f.PackageKey),
                    credits = f.CreditsPurchased,
                    bonus = f.BonusCredits,
                    status = f.Status
                })
            });
        }
    }
}
