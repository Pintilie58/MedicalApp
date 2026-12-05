using MedicalApp.Services;
using Microsoft.AspNetCore.Mvc;

namespace MedicalApp.Controllers
{
    public class ReferralController : Controller
    {
        private readonly ReferralService _referrals;

        public ReferralController(ReferralService referrals) => _referrals = referrals;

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
                link = $"{Request.Scheme}://{Request.Host}/r/{code}",
                registered = s.Registered,
                paid = s.Paid,
                bonus = s.BonusEarned,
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
