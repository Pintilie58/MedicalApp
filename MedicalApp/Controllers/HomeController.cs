using MedicalApp.Models;
using MedicalApp.Services;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;

namespace MedicalApp.Controllers
{
    public class HomeController : Controller
    {
        private readonly PromotionService _promotions;
        private readonly ReferralService _referrals;

        public HomeController(PromotionService promotions, ReferralService referrals)
        {
            _promotions = promotions;
            _referrals = referrals;
        }

        public async Task<IActionResult> Index()
        {
            // If already logged in, go straight to Dashboard (skip login form).
            if (!string.IsNullOrEmpty(HttpContext.Session.GetString("UserEmail")))
                return RedirectToAction("Dashboard", "Account");

            // Public visitors are individuals → the landing advertises the B2C discount.
            var promo = await _promotions.GetAsync(AccountTypes.Individual);
            ViewData["LandingDiscountPercent"] = promo.HasDiscount ? promo.DiscountPercent : 0;

            // NOT logged in → marketing landing page (new) instead of the
            // old login form. The old login form is still reachable directly
            // via /Home/Auth (route unchanged behavior, just different name).
            return View("Landing");
        }

        /// <summary>
        /// Renders the legacy login + register form. This was previously the
        /// default <c>/</c> page; landing now lives there. All "Sign in" and
        /// "Register" links from the landing point here. Re-uses the existing
        /// <c>Index.cshtml</c> view unchanged.
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> Auth(string? tab = null, string? flow = null)
        {
            if (!string.IsNullOrEmpty(HttpContext.Session.GetString("UserEmail")))
                return RedirectToAction("Dashboard", "Account");

            ViewData["LoginModel"] = new LoginViewModel();
            ViewData["RegisterModel"] = new RegisterViewModel();
            if (!string.IsNullOrEmpty(tab))
                ViewData["ActiveTab"] = tab; // "login" or "register"

            // Friend invite (/r/CODE sets the cookie): pre-fill the code and the matching account type.
            if (Request.Cookies.TryGetValue(ReferralService.CookieName, out var refCode))
            {
                var owner = await _referrals.FindOwnerAsync(refCode);
                if (owner != null)
                {
                    var rm = (RegisterViewModel)ViewData["RegisterModel"]!;
                    rm.PromoCode = owner.ReferralCode;
                    rm.UserType = AccountTypes.Normalize(owner.UserType);
                }
            }

            // ?flow=free is set by Landing.cshtml's four "free interpretation"
            // CTAs (HeroCtaPrimary, PillarIndCta, CompareCta, PricingCta).
            // When present, the Register view hides the "Clinic" account type
            // option so B2B signup is blocked for that flow — B2B/B2C pillar
            // buttons on the landing remain unaffected.
            if (string.Equals(flow, "free", StringComparison.OrdinalIgnoreCase))
                ViewData["Flow"] = "free";

            // ?flow=credits — the landing's "Credits −20%" button: after sign-in /
            // registration the user lands straight on the credit packages page.
            if (string.Equals(flow, "credits", StringComparison.OrdinalIgnoreCase))
                HttpContext.Session.SetString("PostLoginGoTo", "credits");

            return View("Index");
        }

        // Public terms page (currently: referral program rules), in the visitor's UI language.
        [HttpGet]
        public IActionResult Terms() => View();

        [HttpPost]
        // Public printable checklist with the 9 PhenoAge tests (linked from reports and e-mails).
        [HttpGet]
        public IActionResult LabSheet(string? missing, string? lang)
        {
            if (!string.IsNullOrWhiteSpace(lang) && SupportedLanguagesConfig.All.Any(l => l.Code == lang))
            {
                var c = new System.Globalization.CultureInfo(lang);
                System.Globalization.CultureInfo.CurrentCulture = c;
                System.Globalization.CultureInfo.CurrentUICulture = c;
            }
            ViewData["Missing"] = (missing ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(k => PhenoAgeCalculator.Keys.Contains(k)).ToHashSet();
            return View();
        }

        // Sends the lab checklist to the signed-in user's own e-mail address.
        [HttpPost, ValidateAntiForgeryToken]
        public async Task<IActionResult> EmailLabSheet(string? missing, string? lang, [FromServices] IEmailService email, [FromServices] ILogger<HomeController> log)
        {
            var to = HttpContext.Session.GetString("UserEmail");
            if (string.IsNullOrEmpty(to)) return RedirectToAction("Index");
            var l = !string.IsNullOrWhiteSpace(lang) && SupportedLanguagesConfig.All.Any(x => x.Code == lang)
                ? lang : System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            var miss = (missing ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(k => PhenoAgeCalculator.Keys.Contains(k)).ToHashSet();
            string status;
            try
            {
                await email.SendEmailAsync(to, PhenoAgeTexts.T("lsTitle", l), LabSheetEmailHtml(l, miss));
                status = "sent";
            }
            catch (Exception ex)
            {
                log.LogWarning(ex, "Lab sheet e-mail failed");
                status = "fail";
            }
            return Redirect($"/Home/LabSheet?lang={l}&missing={string.Join(",", miss)}&email={status}");
        }

        private static string LabSheetEmailHtml(string lang, HashSet<string> missing)
        {
            static string H(string x) => System.Net.WebUtility.HtmlEncode(x);
            string T(string k) => H(PhenoAgeTexts.T(k, lang));
            var sb = new System.Text.StringBuilder("<div style='font-family:Arial,Helvetica,sans-serif;color:#1f2d24;max-width:640px;'>");
            sb.Append("<div style='border-bottom:3px solid #2E7D4F;padding-bottom:8px;'><b style='color:#2E7D4F;font-size:20px;'>M+ MyMedicalApp.NET</b></div>");
            sb.Append($"<h2 style='color:#2E4A37;font-size:19px;margin:14px 0 6px;'>{T("lsTitle")}</h2><p>{T("lsIntro")}</p>");
            sb.Append($"<table width='100%' cellpadding='6' cellspacing='0' style='border-collapse:collapse;font-size:14px;'><tr style='background:#E3F1E7;'><th style='text-align:left;border-bottom:2px solid #7A9180;'>☐</th><th style='text-align:left;border-bottom:2px solid #7A9180;'>{T("lsColAnalysis")}</th><th style='text-align:left;border-bottom:2px solid #7A9180;'>{T("lsColHow")}</th></tr>");
            foreach (var k in PhenoAgeCalculator.Keys)
            {
                bool m = missing.Contains(k);
                sb.Append($"<tr style='{(m ? "background:#FFF6E8;" : "")}'><td style='border-bottom:1px solid #C9D6CC;'>☐</td><td style='border-bottom:1px solid #C9D6CC;'><b>{H(PhenoAgeCalculator.MarkerName(k, lang))}</b>{(m ? $" <span style='color:#C77700;font-size:12px;font-weight:bold;'>({T("lsMissingBadge")})</span>" : "")}</td><td style='border-bottom:1px solid #C9D6CC;'>{T("lsH_" + k)}</td></tr>");
            }
            sb.Append($"</table><h3 style='color:#2E4A37;font-size:16px;margin:16px 0 6px;'>{T("lsTipsTitle")}</h3><ul>");
            for (int i = 1; i <= 5; i++) sb.Append($"<li>{T("lsTip" + i)}</li>");
            sb.Append($"</ul><p style='font-weight:bold;color:#2E7D4F;'>{T("lsAfter")}</p>");
            sb.Append($"<p><a href='{PhenoAgeCalculator.PublicSite}/Home/LabSheet?lang={lang}&amp;missing={string.Join(",", missing)}' style='display:inline-block;background:#2E7D4F;color:#fff;text-decoration:none;font-weight:bold;padding:8px 16px;border-radius:18px;'>{T("lsPrint")}</a></p>");
            sb.Append($"<p style='font-size:11px;color:#6B7B70;font-style:italic;'>{T("pDisc")}</p></div>");
            return sb.ToString();
        }

        public IActionResult SetLanguage(string culture, string? returnUrl = null)
        {
            if (!string.IsNullOrEmpty(culture))
            {
                Response.Cookies.Append(
                    CookieRequestCultureProvider.DefaultCookieName,
                    CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)),
                    new CookieOptions { Expires = DateTimeOffset.UtcNow.AddYears(1), IsEssential = true }
                );
            }
            return LocalRedirect(string.IsNullOrEmpty(returnUrl) ? "/" : returnUrl);
        }

        public IActionResult Error()
        {
            return View();
        }
    }
}
