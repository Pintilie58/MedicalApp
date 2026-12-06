using MedicalApp.Data;
using MedicalApp.Models;
using MedicalApp.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace MedicalApp.Controllers
{
    public class AccountController : Controller
    {
        private readonly AppDbContext _db;
        private readonly IEmailService _emailService;
        private readonly PendingRegistrationStore _pendingStore;
        private readonly AdminSettings _adminSettings;
        private readonly ReferralService _referrals;
        private readonly ILogger<AccountController> _logger;

        public AccountController(
            AppDbContext db,
            IEmailService emailService,
            PendingRegistrationStore pendingStore,
            Microsoft.Extensions.Options.IOptions<AdminSettings> adminOptions,
            ReferralService referrals,
            ILogger<AccountController> logger)
        {
            _referrals = referrals;
            _db = db;
            _emailService = emailService;
            _pendingStore = pendingStore;
            _adminSettings = adminOptions.Value;
            _logger = logger;
        }

        // =====================================================================
        //  AJAX endpoint: validate promo code in real time on the register form.
        //  Returns JSON: { valid: bool, message: string, credits: int }
        // =====================================================================
        [HttpGet]
        public async Task<IActionResult> CheckPromoCode(string code, string? lang = null)
        {
            // Force the requested language on this thread so Loc.T returns the right strings
            if (!string.IsNullOrWhiteSpace(lang))
            {
                try
                {
                    var ci = new System.Globalization.CultureInfo(lang);
                    System.Globalization.CultureInfo.CurrentCulture = ci;
                    System.Globalization.CultureInfo.CurrentUICulture = ci;
                }
                catch { /* invalid lang -> keep request culture */ }
            }

            if (string.IsNullOrWhiteSpace(code))
                return Json(new { valid = false, message = string.Empty, credits = 0 });

            var codeNorm = code.Trim().ToLower();
            var promo = await _db.PromoCodes
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Code.ToLower() == codeNorm);

            if (promo == null && await _referrals.FindOwnerAsync(code) != null)
            {
                return Json(new
                {
                    valid = true,
                    message = string.Format(Loc.T("RefCodeValid"), ReferralService.FriendDiscountPercent),
                    credits = 0
                });
            }

            if (promo == null || !promo.IsCurrentlyValid())
            {
                return Json(new
                {
                    valid = false,
                    message = Loc.T("PromoCodeInvalid"),
                    credits = 0
                });
            }

            return Json(new
            {
                valid = true,
                message = string.Format(Loc.T("PromoCodeValidOffer"), promo.CreditsToAdd),
                credits = promo.CreditsToAdd
            });
        }

        // ---------- Register (Step 1: request verification code) ----------

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Register(RegisterViewModel model)
        {
            // If the visitor arrived through a "free interpretation" CTA the
            // Register view carries a hidden <input name="flow" value="free">.
            // We honour it server-side by forcing UserType=Individual — that
            // way even a hand-crafted POST that flips UserType back to
            // "Clinic" gets ignored, and the block is defensive (not just UI).
            var isFreeFlow = string.Equals(Request.Form["flow"], "free", StringComparison.OrdinalIgnoreCase);
            if (isFreeFlow)
            {
                model.UserType = AccountTypes.Individual;
                model.ClinicName = null;
                model.ClinicCity = null;
                model.ClinicAddress = null;
                model.CabinetName = null;
                ViewData["Flow"] = "free";
            }

            // Anything unrecognised becomes "Individual" (see AccountTypes), so a
            // hand-crafted POST cannot invent an account type.
            model.UserType = AccountTypes.Normalize(model.UserType);

            // CAM: dacă userul a ales "Clinic", numele clinicii / localitatea /
            // adresa devin obligatorii. Validăm aici pentru că [Required] pe
            // ViewModel ar bloca și fluxul "Individual".
            if (AccountTypes.IsClinic(model.UserType))
            {
                if (string.IsNullOrWhiteSpace(model.ClinicName))
                    ModelState.AddModelError(nameof(model.ClinicName), Loc.T("ClinicNameRequired"));
                if (string.IsNullOrWhiteSpace(model.ClinicCity))
                    ModelState.AddModelError(nameof(model.ClinicCity), Loc.T("ClinicCityRequired"));
                if (string.IsNullOrWhiteSpace(model.ClinicAddress))
                    ModelState.AddModelError(nameof(model.ClinicAddress), Loc.T("ClinicAddressRequired"));
                model.CabinetName = null;
            }
            else if (AccountTypes.IsCabinet(model.UserType))
            {
                // CM: the practice name is the only extra field, and it is required.
                if (string.IsNullOrWhiteSpace(model.CabinetName))
                    ModelState.AddModelError(nameof(model.CabinetName), Loc.T("CabinetNameRequired"));
                model.ClinicName = null;
                model.ClinicCity = null;
                model.ClinicAddress = null;
            }
            else
            {
                model.CabinetName = null;
            }

            if (!ModelState.IsValid)
            {
                ViewData["LoginModel"] = new LoginViewModel();
                ViewData["RegisterModel"] = model;
                ViewData["ActiveTab"] = "register";
                return View("~/Views/Home/Index.cshtml");
            }

            var email = model.Email.Trim().ToLowerInvariant();
            if (string.IsNullOrWhiteSpace(model.PromoCode) && Request.Cookies.TryGetValue(ReferralService.CookieName, out var refCookie))
                model.PromoCode = refCookie;

            // Defensive: an email is considered "taken" if it exists in EITHER
            // the Users table OR in the Clinics table (orphan Clinic row left
            // over from a previously-deleted User would otherwise crash later
            // in VerifyEmail with a SQL 2601 unique-index violation on
            // IX_Clinics_UserEmail). Both tables are checked here so the user
            // gets the friendly "email already exists" message early.
            var userExists   = await _db.Users.AnyAsync(u => u.Email == email);
            var clinicExists = await _db.Clinics.AnyAsync(c => c.UserEmail == email);
            if (userExists || clinicExists)
            {
                ModelState.AddModelError(string.Empty, Loc.T("EmailAlreadyExists"));
                ViewData["LoginModel"] = new LoginViewModel();
                ViewData["RegisterModel"] = model;
                ViewData["ActiveTab"] = "register";
                return View("~/Views/Home/Index.cshtml");
            }

            // Store pending registration and send verification code
            var code = PasswordGenerator.GenerateNumericCode(4);
            _pendingStore.Save(new PendingRegistration
            {
                Email = email,
                HashedPassword = BCrypt.Net.BCrypt.HashPassword(model.Parola),
                VerificationCode = code,
                ExpiresAt = DateTime.UtcNow.AddMinutes(10),
                AttemptsLeft = 5,
                // Persist the promo code typed at register, so it can be applied
                // on successful email verification (VerifyEmail action).
                PromoCode = string.IsNullOrWhiteSpace(model.PromoCode)
                    ? null
                    : model.PromoCode.Trim(),
                // CAM: carry the clinic-specific fields through email verification
                // so we can create the matching Clinic row right after the user
                // confirms their email.
                UserType = AccountTypes.Normalize(model.UserType),
                CabinetName = AccountTypes.IsCabinet(model.UserType)
                    ? model.CabinetName?.Trim()
                    : null,
                ClinicName = model.ClinicName?.Trim(),
                ClinicCity = model.ClinicCity?.Trim(),
                ClinicAddress = model.ClinicAddress?.Trim()
            });

            try
            {
                await _emailService.SendEmailAsync(
                    email,
                    Loc.T("VerifyEmailSubject"),
                    BuildVerificationEmailBody(code));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending verification email to {Email}", email);
                _pendingStore.Remove(email);
                ModelState.AddModelError(string.Empty, Loc.T("EmailSendFailed"));
                ViewData["LoginModel"] = new LoginViewModel();
                ViewData["RegisterModel"] = model;
                ViewData["ActiveTab"] = "register";
                return View("~/Views/Home/Index.cshtml");
            }

            return RedirectToAction("VerifyEmail", new { email });
        }

        // ---------- Register (Step 2: verify email with 4-digit code) ----------

        [HttpGet]
        public IActionResult VerifyEmail(string? email)
        {
            if (string.IsNullOrEmpty(email))
                return RedirectToAction("Index", "Home");

            var normalized = email.Trim().ToLowerInvariant();
            var pending = _pendingStore.Get(normalized);
            if (pending == null)
            {
                TempData["ErrorMessage"] = Loc.T("VerificationExpired");
                return RedirectToAction("Index", "Home");
            }

            return View(new VerifyEmailViewModel { Email = normalized });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> VerifyEmail(VerifyEmailViewModel model)
        {
            if (!ModelState.IsValid)
                return View(model);

            var email = model.Email.Trim().ToLowerInvariant();
            var pending = _pendingStore.Get(email);

            if (pending == null)
            {
                TempData["ErrorMessage"] = Loc.T("VerificationExpired");
                return RedirectToAction("Index", "Home");
            }

            if (pending.VerificationCode != model.Code)
            {
                pending.AttemptsLeft--;
                if (pending.AttemptsLeft <= 0)
                {
                    _pendingStore.Remove(email);
                    TempData["ErrorMessage"] = Loc.T("TooManyAttempts");
                    return RedirectToAction("Index", "Home");
                }
                _pendingStore.Save(pending);
                ModelState.AddModelError(string.Empty,
                    string.Format(Loc.T("InvalidCodeTriesLeft"), pending.AttemptsLeft));
                return View(model);
            }

            // Code matches → create user
            var user = new User
            {
                Email = pending.Email,
                Parola = pending.HashedPassword,
                Credite = 0,
                DataC = DateTime.UtcNow,
                CreditConsum = 0,
                CreditRest = 0,
                FreeArchiveUntil = MedicalApp.Services.ArchiveAccessService.FreeUntilFrom(DateTime.UtcNow),
                IsAdmin = _adminSettings.IsAdminEmail(pending.Email),
                UserType = AccountTypes.Normalize(pending.UserType),
                CabinetName = AccountTypes.IsCabinet(pending.UserType)
                    ? pending.CabinetName?.Trim()
                    : null,
                RegistrationLanguage = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName
            };

            // Apply promo code (if any and valid) - case-insensitive lookup.
            // Promo credits go to the SEPARATE Bonus pool, NOT to user.Credite (paid).
            int bonusGranted = 0;
            string? appliedCode = null;
            bool referralLinked = false, referralWrongModule = false;
            await _referrals.AssignCodeAsync(user);
            if (!string.IsNullOrWhiteSpace(pending.PromoCode))
            {
                var codeNorm = pending.PromoCode.Trim().ToLower();
                var promo = await _db.PromoCodes
                    .FirstOrDefaultAsync(p => p.Code.ToLower() == codeNorm);

                var refOwner = promo == null ? await _referrals.FindOwnerAsync(pending.PromoCode) : null;
                if (refOwner != null)
                {
                    // Friend invite: freemium credit as usual + one-time 25% off the first package.
                    user.BonusCredits = 1;
                    user.BonusCreditsConsumed = 0;
                    if (string.Equals(AccountTypes.Normalize(refOwner.UserType), user.UserType, StringComparison.OrdinalIgnoreCase))
                    {
                        user.ReferredByEmail = refOwner.Email;
                        referralLinked = true;
                    }
                    else referralWrongModule = true;
                    _logger.LogInformation("Referral code {Code} used at register by {Email} (linked={Linked}).",
                        refOwner.ReferralCode, pending.Email, referralLinked);
                }
                else if (promo != null && promo.IsCurrentlyValid())
                {
                    user.BonusCredits = promo.CreditsToAdd;
                    user.BonusCreditsConsumed = 0;
                    bonusGranted = promo.CreditsToAdd;
                    appliedCode = promo.Code;
                    promo.TimesUsed++;
                    _logger.LogInformation(
                        "Promo code {Code} redeemed by {Email} for {Credits} bonus credits.",
                        promo.Code, pending.Email, promo.CreditsToAdd);
                }
                else
                {
                    _logger.LogInformation(
                        "Promo code {Code} entered by {Email} at register is invalid/expired - ignored.",
                        codeNorm, pending.Email);
                    // Promo failed validation → fall back to the default freemium
                    // grant of 1 bonus credit, same as users who didn't enter any code.
                    user.BonusCredits = 1;
                    user.BonusCreditsConsumed = 0;
                }
            }
            else
            {
                // Freemium default: every new B2C user gets 1 bonus credit so they
                // can try the service for free. The resulting PDF is blurred until
                // they buy a paid pack (see PdfReportGenerator freemium path).
                // Clinics (B2B) also receive it — harmless, since clinics buy
                // packs immediately to unlock the CAM dashboard anyway.
                user.BonusCredits = 1;
                user.BonusCreditsConsumed = 0;
            }

            _db.Users.Add(user);

            // Auto-create the default "self" profile for the new user so the
            // Interpretation page dropdown is pre-populated instead of empty.
            // Previously this was only handled by StartupSeed at boot time,
            // which does NOT cover users who register after the app is
            // already running (fix — Feb 2026 bug report). Discriminator is
            // IsDefault=true; the Name is a localized display label so each
            // new user sees the profile in their own UI language ("Eu" for
            // Romanian, "Me" for English, "Moi" for French, etc.).
            _db.Profiles.Add(new Profile
            {
                UserEmail = user.Email,
                Name = Loc.T("DefaultProfileNameSelf"),
                Relationship = "self",
                IsDefault = true,
                CreatedAt = DateTime.UtcNow
            });

            // CAM: dacă userul s-a înregistrat ca Clinică, creăm imediat și rândul
            // Clinic asociat (1:1 cu User.Email). Folderele pe disk NU se creează
            // acum — abia după PRIMA cumpărare de credite (vezi CreditsController).
            //
            // Idempotent upsert: dacă există deja un rând orfan în Clinics cu
            // acest UserEmail (de la o încercare anterioară de înregistrare ștearsă
            // doar parțial din DB), îl refolosim — nu mai crapă cu SQL 2601 pe
            // IX_Clinics_UserEmail. Folosim Trim/Lower pe email pentru a alinia
            // cheia cu validarea de la Register.
            if (user.UserType == "Clinic" &&
                !string.IsNullOrWhiteSpace(pending.ClinicName) &&
                !string.IsNullOrWhiteSpace(pending.ClinicCity) &&
                !string.IsNullOrWhiteSpace(pending.ClinicAddress))
            {
                var existingClinic = await _db.Clinics
                    .FirstOrDefaultAsync(c => c.UserEmail == pending.Email);

                if (existingClinic == null)
                {
                    _db.Clinics.Add(new Clinic
                    {
                        UserEmail = pending.Email,
                        Name = pending.ClinicName!.Trim(),
                        City = pending.ClinicCity!.Trim(),
                        Address = pending.ClinicAddress!.Trim(),
                        CreatedAt = DateTime.UtcNow
                    });
                }
                else
                {
                    // Orphan Clinic row leftover — refresh its data with the
                    // values the user just typed during this new registration.
                    // CreatedAt is preserved so we don't rewrite history.
                    existingClinic.Name    = pending.ClinicName!.Trim();
                    existingClinic.City    = pending.ClinicCity!.Trim();
                    existingClinic.Address = pending.ClinicAddress!.Trim();
                }
            }

            await _db.SaveChangesAsync();
            _pendingStore.Remove(email);

            Response.Cookies.Delete(ReferralService.CookieName);

            // Build success message with promo info, so the user clearly sees the bonus
            if (referralLinked)
            {
                TempData["SuccessMessage"] = string.Format(Loc.T("RegistrationSuccessReferral"), ReferralService.FriendDiscountPercent);
            }
            else if (referralWrongModule)
            {
                TempData["SuccessMessage"] = Loc.T("RegistrationSuccessReferralWrongModule");
            }
            else if (bonusGranted > 0)
            {
                TempData["SuccessMessage"] = string.Format(
                    Loc.T("RegistrationSuccessWithPromo"),
                    bonusGranted, appliedCode);
            }
            else if (!string.IsNullOrWhiteSpace(pending.PromoCode))
            {
                // Promo entered but rejected — user still gets the default freemium bonus.
                TempData["SuccessMessage"] = Loc.T("RegistrationSuccessPromoInvalidFreebie");
            }
            else
            {
                // Default freemium: 1 free interpretation, blurred PDF until upgrade.
                TempData["SuccessMessage"] = Loc.T("RegistrationSuccessFreebie");
            }

            // Auto-login the freshly verified user (fix Feb 2026 bug report):
            // previously we did `RedirectToAction("Index", "Home")` here, which
            // routes to HomeController.Index — and that action shows the
            // marketing Landing page when the visitor has no session cookie.
            // Users reported feeling stuck on Landing after typing the 4-digit
            // code instead of being able to immediately spend their free credit.
            // Setting the session cookie now means the "if (Session.UserEmail)"
            // guards on Home/Index, Dashboard, Interpretation/Upload etc. all
            // recognise the user, and the follow-up redirect below sends them
            // straight to the right destination for their account type.
            HttpContext.Session.SetString("UserEmail", user.Email);
            HttpContext.Session.SetString("JustLoggedIn", "1");
            if (referralLinked) HttpContext.Session.SetString("RefWelcome", "1");

            if (string.Equals(user.UserType, "Clinic", StringComparison.OrdinalIgnoreCase))
            {
                // B2B clinic → CAM Dashboard. Cache ClinicId on session so the
                // 3-second polling on batch progress can skip the DB lookup
                // (same optimisation Login does at line ~470).
                var clinicId = await _db.Clinics.AsNoTracking()
                    .Where(c => c.UserEmail == user.Email)
                    .Select(c => c.Id)
                    .FirstOrDefaultAsync();
                if (clinicId > 0)
                    HttpContext.Session.SetInt32("ClinicId", clinicId);
                return RedirectToAction("Index", "Dashboard", new { area = "CAM" });
            }

            // B2C individual — land directly on the free-interpretation upload
            // page so the visitor can consume their bonus credit right away.
            return RedirectToAction("Upload", "Interpretation");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResendCode(string email)
        {
            if (string.IsNullOrEmpty(email))
                return RedirectToAction("Index", "Home");

            var normalized = email.Trim().ToLowerInvariant();
            var pending = _pendingStore.Get(normalized);
            if (pending == null)
            {
                TempData["ErrorMessage"] = Loc.T("VerificationExpired");
                return RedirectToAction("Index", "Home");
            }

            // Generate new code, extend expiry, reset attempts
            pending.VerificationCode = PasswordGenerator.GenerateNumericCode(4);
            pending.ExpiresAt = DateTime.UtcNow.AddMinutes(10);
            pending.AttemptsLeft = 5;
            _pendingStore.Save(pending);

            try
            {
                await _emailService.SendEmailAsync(
                    normalized,
                    Loc.T("VerifyEmailSubject"),
                    BuildVerificationEmailBody(pending.VerificationCode));
                TempData["SuccessMessage"] = Loc.T("CodeResent");
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error resending verification email to {Email}", normalized);
                TempData["ErrorMessage"] = Loc.T("EmailSendFailed");
            }

            return RedirectToAction("VerifyEmail", new { email = normalized });
        }

        // ---------- Login ----------

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Login(LoginViewModel model)
        {
            if (!ModelState.IsValid)
            {
                ViewData["LoginModel"] = model;
                ViewData["RegisterModel"] = new RegisterViewModel();
                ViewData["ActiveTab"] = "login";
                return View("~/Views/Home/Index.cshtml");
            }

            var email = model.Email.Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email);

            if (user == null || !BCrypt.Net.BCrypt.Verify(model.Parola, user.Parola))
            {
                ModelState.AddModelError(string.Empty, Loc.T("InvalidCredentials"));
                ViewData["LoginModel"] = model;
                ViewData["RegisterModel"] = new RegisterViewModel();
                ViewData["ActiveTab"] = "login";
                return View("~/Views/Home/Index.cshtml");
            }

            if (user.IsBlocked)
            {
                ModelState.AddModelError(string.Empty, Loc.T("AccountBlocked"));
                ViewData["LoginModel"] = model;
                ViewData["RegisterModel"] = new RegisterViewModel();
                ViewData["ActiveTab"] = "login";
                return View("~/Views/Home/Index.cshtml");
            }

            // Sync admin flag with AdminSettings.Emails on every login (both directions):
            //   - Promote if email is in the list and user isn't admin yet
            //   - Demote  if user is currently admin but email was removed from the list
            bool shouldBeAdmin = _adminSettings.IsAdminEmail(user.Email);
            if (user.IsAdmin != shouldBeAdmin)
                user.IsAdmin = shouldBeAdmin;

            user.LastLoginAt = DateTime.UtcNow;
            await _db.SaveChangesAsync();

            HttpContext.Session.SetString("UserEmail", user.Email);
            HttpContext.Session.SetString("JustLoggedIn", "1");
            if (await _referrals.HasFriendDiscountAsync(user))
                HttpContext.Session.SetString("RefWelcome", "1");
            // Cache ClinicId la login pentru utilizatorii de tip "Clinic", să
            // putem evita query-ul "SELECT Id FROM Clinics WHERE UserEmail=..."
            // pe căile hot (cum e polling-ul de progress care rulează la 3s).
            // Pentru utilizatorii non-Clinic sau cei fără rând în Clinics
            // (improbabil dar posibil), sărim peste — fast path-ul din Status
            // se descurcă cu fallback la DB.
            if (string.Equals(user.UserType, "Clinic", StringComparison.OrdinalIgnoreCase))
            {
                var clinicId = await _db.Clinics.AsNoTracking()
                    .Where(c => c.UserEmail == user.Email)
                    .Select(c => c.Id)
                    .FirstOrDefaultAsync();
                if (clinicId > 0)
                    HttpContext.Session.SetInt32("ClinicId", clinicId);
            }
            if (HttpContext.Session.GetString("PostLoginGoTo") == "credits")
            {
                HttpContext.Session.Remove("PostLoginGoTo");
                return RedirectToAction("Buy", "Credits");
            }
            return RedirectToAction("Dashboard", "Account");
        }

        /// <summary>
        /// Clinic (B2B) accounts must re-type their login password before entering the
        /// Individuals module (modal on the CAM pages). Wrong password → back to the CAM
        /// dashboard with the modal re-opened and an error.
        /// </summary>
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ConfirmPersonalMode(string? password)
        {
            var email = HttpContext.Session.GetString("UserEmail");
            if (string.IsNullOrEmpty(email))
                return RedirectToAction("Index", "Home");

            var user = await _db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Email == email);
            if (user == null)
                return RedirectToAction("Index", "Home");

            var attempts = HttpContext.Session.GetInt32("PersonalModeAttempts") ?? 0;
            bool ok = attempts < 5
                      && !string.IsNullOrEmpty(password)
                      && BCrypt.Net.BCrypt.Verify(password, user.Parola);
            if (!ok)
            {
                HttpContext.Session.SetInt32("PersonalModeAttempts", attempts + 1);
                TempData["PersonalModeError"] = Loc.T("PersonalModeWrong");
                return RedirectToAction("Index", "Dashboard", new { area = "CAM" });
            }

            HttpContext.Session.Remove("PersonalModeAttempts");
            HttpContext.Session.SetString("PersonalModeConfirmed", "1");
            return RedirectToAction(nameof(Dashboard));
        }

        public async Task<IActionResult> Dashboard()
        {
            var email = HttpContext.Session.GetString("UserEmail");
            if (string.IsNullOrEmpty(email))
                return RedirectToAction("Index", "Home");

            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email);
            if (user == null)
            {
                HttpContext.Session.Clear();
                return RedirectToAction("Index", "Home");
            }

            // CAM: doar dacă utilizatorul tocmai s-a logat (sau a fost redirectat
            // după login). Folosim un flag de sesiune ca să nu blocăm utilizatorii
            // Clinic să-și acceseze panoul personal manual din meniu.
            if (string.Equals(user.UserType, "Clinic", StringComparison.OrdinalIgnoreCase) &&
                HttpContext.Session.GetString("JustLoggedIn") == "1")
            {
                HttpContext.Session.Remove("JustLoggedIn");
                return RedirectToAction("Index", "Dashboard", new { area = "CAM" });
            }

            // CAM: Personal mode is entered only through the password confirmation
            // (ConfirmPersonalMode). A direct URL sends the clinic back to its
            // dashboard with the confirmation modal opened.
            if (string.Equals(user.UserType, "Clinic", StringComparison.OrdinalIgnoreCase) &&
                HttpContext.Session.GetString("PersonalModeConfirmed") != "1")
            {
                return RedirectToAction("Index", "Dashboard", new { area = "CAM", personal = 1 });
            }

            ViewBag.FriendDiscount = await _referrals.HasFriendDiscountAsync(user);
            return View(user);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public IActionResult Logout()
        {
            HttpContext.Session.Clear();
            return RedirectToAction("Index", "Home");
        }

        // ---------- Forgot Password (step 1: request reset link) ----------

        [HttpGet]
        public IActionResult ForgotPassword()
        {
            return View(new ForgotPasswordViewModel());
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ForgotPassword(ForgotPasswordViewModel model)
        {
            if (!ModelState.IsValid)
                return View(model);

            var email = model.Email.Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == email);

            if (user == null)
            {
                ModelState.AddModelError(string.Empty, Loc.T("EmailNotRegistered"));
                return View(model);
            }

            // Generate secure token valid for 30 minutes
            user.PasswordResetToken = PasswordGenerator.GenerateToken(48);
            user.PasswordResetTokenExpiry = DateTime.UtcNow.AddMinutes(30);
            await _db.SaveChangesAsync();

            var resetLink = Url.Action(
                action: "ResetPassword",
                controller: "Account",
                values: new { token = user.PasswordResetToken, email = user.Email },
                protocol: Request.Scheme,
                host: Request.Host.Value);

            try
            {
                await _emailService.SendEmailAsync(email, Loc.T("EmailSubject"),
                    BuildResetEmailBody(resetLink ?? string.Empty));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error sending password reset email to {Email}", email);
                ModelState.AddModelError(string.Empty, Loc.T("EmailSendFailed"));
                return View(model);
            }

            TempData["SuccessMessage"] = Loc.T("ResetLinkSent");
            TempData["ActiveTab"] = "login";
            return RedirectToAction("Index", "Home");
        }

        // ---------- Reset Password (step 2: set new password via link) ----------

        [HttpGet]
        public async Task<IActionResult> ResetPassword(string? token, string? email)
        {
            if (string.IsNullOrEmpty(token) || string.IsNullOrEmpty(email))
                return View("ResetPasswordInvalid");

            var normalizedEmail = email.Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == normalizedEmail);

            if (user == null
                || user.PasswordResetToken != token
                || user.PasswordResetTokenExpiry == null
                || user.PasswordResetTokenExpiry < DateTime.UtcNow)
            {
                return View("ResetPasswordInvalid");
            }

            return View(new ResetPasswordViewModel { Token = token, Email = normalizedEmail });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetPassword(ResetPasswordViewModel model)
        {
            if (!ModelState.IsValid)
                return View(model);

            var normalizedEmail = model.Email.Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == normalizedEmail);

            if (user == null
                || user.PasswordResetToken != model.Token
                || user.PasswordResetTokenExpiry == null
                || user.PasswordResetTokenExpiry < DateTime.UtcNow)
            {
                return View("ResetPasswordInvalid");
            }

            user.Parola = BCrypt.Net.BCrypt.HashPassword(model.Parola);
            user.PasswordResetToken = null;
            user.PasswordResetTokenExpiry = null;
            await _db.SaveChangesAsync();

            TempData["SuccessMessage"] = Loc.T("ResetPasswordSuccess");
            TempData["ActiveTab"] = "login";
            return RedirectToAction("Index", "Home");
        }

        // ---------- Email body builders ----------

        private static string BuildVerificationEmailBody(string code)
        {
            var greeting = Loc.T("EmailGreeting");
            var intro = Loc.T("VerifyEmailIntro");
            var expiry = Loc.T("VerifyEmailExpiry");
            var ignore = Loc.T("EmailIgnoreIfNotRequested");
            var regards = Loc.T("EmailRegards");

            return $@"
<div style='font-family: Arial, sans-serif; max-width: 600px; margin: 0 auto; padding: 20px;'>
    <h2 style='color: #0d6efd;'>MyMedicalApp.NET</h2>
    <p>{greeting}</p>
    <p>{intro}</p>
    <div style='background: #f8f9fa; border: 2px solid #0d6efd; border-radius: 10px; padding: 28px; text-align: center; margin: 24px 0;'>
        <span style='font-family: monospace; font-size: 42px; font-weight: bold; color: #0d6efd; letter-spacing: 12px;'>{System.Net.WebUtility.HtmlEncode(code)}</span>
    </div>
    <p style='color: #6c757d; font-size: 0.9em;'>{expiry}</p>
    <p style='color: #6c757d; font-size: 0.9em;'>{ignore}</p>
    <hr style='border: none; border-top: 1px solid #dee2e6; margin: 20px 0;' />
    <p style='color: #6c757d; font-size: 0.9em;'>{regards}</p>
</div>";
        }

        private static string BuildResetEmailBody(string resetLink)
        {
            var greeting = Loc.T("EmailGreeting");
            var intro = Loc.T("EmailResetLinkIntro");
            var buttonText = Loc.T("EmailResetLinkButton");
            var expiry = Loc.T("EmailLinkExpiryNote");
            var ignore = Loc.T("EmailIgnoreIfNotRequested");
            var regards = Loc.T("EmailRegards");

            return $@"
<div style='font-family: Arial, sans-serif; max-width: 600px; margin: 0 auto; padding: 20px;'>
    <h2 style='color: #0d6efd;'>MyMedicalApp.NET</h2>
    <p>{greeting}</p>
    <p>{intro}</p>
    <div style='text-align: center; margin: 30px 0;'>
        <a href='{resetLink}' style='display: inline-block; background: #0d6efd; color: #ffffff; text-decoration: none; padding: 12px 24px; border-radius: 8px; font-weight: bold;'>
            {buttonText}
        </a>
    </div>
    <p style='color: #6c757d; font-size: 0.9em;'>{expiry}</p>
    <p style='color: #6c757d; font-size: 0.9em;'>{ignore}</p>
    <hr style='border: none; border-top: 1px solid #dee2e6; margin: 20px 0;' />
    <p style='color: #6c757d; font-size: 0.85em; word-break: break-all;'>{System.Net.WebUtility.HtmlEncode(resetLink)}</p>
    <p style='color: #6c757d; font-size: 0.9em;'>{regards}</p>
</div>";
        }
    }
}
