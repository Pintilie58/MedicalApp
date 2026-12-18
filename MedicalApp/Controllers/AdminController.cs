using MedicalApp.Attributes;
using MedicalApp.Data;
using MedicalApp.Models;
using MedicalApp.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MedicalApp.Controllers
{
    [AdminAuthorize]
    public class AdminController : Controller
    {
        private readonly AppDbContext _db;
        private readonly IEmailService _emailService;
        private readonly DailySummaryService _dailySummaryService;
        private readonly GeminiPricing _pricing;
        private readonly GeminiSettings _geminiSettings;
        private readonly LoincMatcherSettings _loincSettings;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly PromotionService _promotions;
        private readonly ICamFileStore _camFiles;
        private readonly ILogger<AdminController> _logger;

        public AdminController(
            AppDbContext db,
            IEmailService emailService,
            DailySummaryService dailySummaryService,
            IOptions<GeminiPricing> pricing,
            IOptions<GeminiSettings> geminiSettings,
            IOptions<LoincMatcherSettings> loincSettings,
            IHttpClientFactory httpClientFactory,
            PromotionService promotions,
            ICamFileStore camFiles,
            ILogger<AdminController> logger)
        {
            _camFiles = camFiles;
            _promotions = promotions;
            _db = db;
            _emailService = emailService;
            _dailySummaryService = dailySummaryService;
            _pricing = pricing.Value;
            _geminiSettings = geminiSettings.Value;
            _loincSettings = loincSettings.Value;
            _httpClientFactory = httpClientFactory;
            _logger = logger;
        }

        // =====================================================================
        //  LOINC microservice health probe (admin-only).
        //  Reads the in-memory snapshot maintained by LoincHealthMonitor
        //  (background service polling /ready every 15s). Returns instantly
        //  (0 ms) — no live HTTP call is issued on the user request path, so
        //  a down microservice never blocks the admin dashboard. Response
        //  shape is unchanged (backward-compatible with the existing widget):
        //    { ok: true,  status: "ok",     loincCount: 12345, latencyMs: 3 }
        //    { ok: false, status: "down",   message: "...",   latencyMs: 2003 }
        // =====================================================================
        /// <summary>
        /// Live state of the background B2C interpretation queue, so the admin
        /// can see whether the concurrency limit is actually squeezing users
        /// before raising it in appsettings.
        /// </summary>
        [HttpGet]
        public async Task<IActionResult> InterpretationQueueStatus(
            [FromServices] InterpretationJobQueue queue)
        {
            var queued = queue.QueuedCount;
            var active = queue.ActiveCount;

            // Rows still marked "processing" in the archive — includes anything
            // orphaned by a crash, which is exactly what we want to notice here.
            var processingRows = await _db.InterpretationHistories
                .AsNoTracking()
                .CountAsync(h => h.Status == "processing");

            return Json(new
            {
                running = Math.Max(0, active - queued),
                queued,
                processingRows,
                maxConcurrent = queue.MaxConcurrent,
                maxPerUser = queue.MaxPerUser
            });
        }

        [HttpGet]
        public IActionResult LoincServiceHealth([FromServices] ILoincHealthState state)        {
            // If the background monitor has not completed its first probe yet
            // (very short window right after app start), fall through with
            // status="unknown" so the widget still renders — do not block.
            var status = state.Status;
            if (status == "disabled")
            {
                return Json(new
                {
                    ok = false,
                    status,
                    message = state.Message,
                    baseUrl = state.BaseUrl,
                    latencyMs = 0
                });
            }

            if (status == "timeout")
            {
                return Json(new
                {
                    ok = false,
                    status,
                    message = Loc.T("AdminMicroserviceTimeout"),
                    baseUrl = state.BaseUrl,
                    latencyMs = state.LatencyMs
                });
            }

            return Json(new
            {
                ok = state.IsUp,
                status,
                loincCount = state.LoincCount,
                message = state.Message,
                baseUrl = state.BaseUrl,
                latencyMs = state.LatencyMs
            });
        }

        // =====================================================================
        //  Manual trigger for the daily summary email (runs the same job that
        //  fires automatically at the configured local hour, useful for tests
        //  and for catching up after the app was offline at the scheduled time).
        // =====================================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SendDailySummaryNow()
        {
            try
            {
                await _dailySummaryService.RunNowAsync();
                TempData["AdminFlash"] = "Daily summary email triggered manually. Check the admin inbox in ~1 minute.";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Manual daily summary trigger failed.");
                TempData["AdminFlash"] = "Daily summary failed: " + ex.Message;
            }
            return RedirectToAction(nameof(Index));
        }

        // =====================================================================
        //  Translation coverage dashboard
        //  EN is treated as the master/source of truth. For every other
        //  language we compute: how many keys it has, which keys it MISSES
        //  (so they'd fall back to EN at runtime), and any "extra" keys
        //  (drift — a key in e.g. RO that doesn't exist in EN — usually a typo).
        //  Also surfaces the top-10 longest translations across all
        //  languages so the admin can stress-test layouts.
        // =====================================================================
        [HttpGet]
        public IActionResult TranslationCoverage()
        {
            var all = Loc.AllTranslations;
            // Master key set: EN.
            if (!all.TryGetValue("en", out var enDict))
            {
                // Safety: if EN is somehow missing, return an empty model
                // rather than throwing — the page will simply show 0 keys.
                return View(new TranslationCoverageViewModel());
            }
            var enKeys = new HashSet<string>(enDict.Keys);

            var vm = new TranslationCoverageViewModel
            {
                TotalEnKeys = enKeys.Count,
            };

            foreach (var lang in Loc.SupportedLanguages)
            {
                if (string.Equals(lang, "en", StringComparison.OrdinalIgnoreCase))
                    continue;
                var dict = all[lang];
                var present = new HashSet<string>(dict.Keys);
                var missing = enKeys.Except(present).OrderBy(k => k).ToList();
                var extra = present.Except(enKeys).OrderBy(k => k).ToList();
                vm.Languages.Add(new TranslationCoverageViewModel.LanguageCoverage
                {
                    Lang = lang,
                    TotalKeys = present.Count,
                    MissingKeys = missing,
                    ExtraKeys = extra,
                    CoveragePct = enKeys.Count == 0
                        ? 100.0
                        : 100.0 * (enKeys.Count - missing.Count) / enKeys.Count,
                });
            }

            // Top-10 longest translations across all (lang, key) pairs.
            vm.Longest = all
                .SelectMany(kv => kv.Value.Select(e => new TranslationCoverageViewModel.LongestTranslation
                {
                    Lang = kv.Key,
                    Key = e.Key,
                    Length = e.Value?.Length ?? 0,
                    Preview = (e.Value ?? "").Length > 120
                        ? (e.Value ?? "").Substring(0, 120) + "…"
                        : (e.Value ?? ""),
                }))
                .OrderByDescending(x => x.Length)
                .Take(10)
                .ToList();

            return View(vm);
        }

        // =====================================================================
        //  Reset AI usage counters
        //  Wipes every row from AiUsageLogs (the dashboard "AI usage (Gemini)"
        //  widget reads from this table). The user-facing InterpretationHistories
        //  table is NOT touched, so no patient/clinic history is lost — only the
        //  admin's internal cost-tracking counters are reset.
        //
        //  After this call the widget will start fresh and show only the
        //  Gemini calls made AFTER the reset.
        // =====================================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetAiUsage()
        {
            try
            {
                int deleted = await _db.AiUsageLogs.ExecuteDeleteAsync();
                _logger.LogInformation("Admin reset AI usage counters: {Count} rows deleted from AiUsageLogs.", deleted);
                TempData["AdminFlash"] = $"AI usage counters reset — {deleted} rows cleared from AiUsageLogs.";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Reset AI usage counters failed.");
                TempData["AdminFlash"] = "Reset failed: " + ex.Message;
            }
            return RedirectToAction(nameof(Index));
        }

        // =====================================================================
        //  Dashboard  (stats overview)
        // =====================================================================
        public async Task<IActionResult> Index()
        {
            var now = DateTime.UtcNow;
            var cutoff7 = now.AddDays(-7);
            var cutoff30 = now.AddDays(-30);

            var totalUsers = await _db.Users.CountAsync();
            var payingUsers = await _db.Users.CountAsync(u => u.TotalPaid > 0);
            var activeUsers = await _db.Users.CountAsync(u => u.CreditConsum > 0);
            var blockedUsers = await _db.Users.CountAsync(u => u.IsBlocked);
            var newUsers7 = await _db.Users.CountAsync(u => u.DataC >= cutoff7);

            var totalBought = await _db.Users.SumAsync(u => (int?)u.Credite) ?? 0;
            var totalConsumed = await _db.Users.SumAsync(u => (int?)u.CreditConsum) ?? 0;
            var totalRemaining = await _db.Users.SumAsync(u => (int?)u.CreditRest) ?? 0;

            var totalBonusGranted = await _db.Users.SumAsync(u => (int?)u.BonusCredits) ?? 0;
            var totalBonusConsumed = await _db.Users.SumAsync(u => (int?)u.BonusCreditsConsumed) ?? 0;
            var totalBonusRemaining = totalBonusGranted - totalBonusConsumed;

            var totalRevenue = await _db.Purchases.SumAsync(p => (decimal?)p.AmountEur) ?? 0m;
            var revenue30 = await _db.Purchases
                .Where(p => p.PurchasedAt >= cutoff30)
                .SumAsync(p => (decimal?)p.AmountEur) ?? 0m;
            var purchases30 = await _db.Purchases.CountAsync(p => p.PurchasedAt >= cutoff30);

            var activePromos = await _db.PromoCodes.CountAsync(p =>
                p.IsActive && p.ValidFrom <= now && p.ValidUntil >= now);

            // Top 10 spenders — left-join with Clinics so the admin sees the
            // clinic name (and the user type badge) directly in the dashboard.
            // For Individuals, ClinicName stays null.
            var topSpenders = await (
                from u in _db.Users
                where u.TotalPaid > 0
                orderby u.TotalPaid descending
                join c in _db.Clinics on u.Email equals c.UserEmail into cj
                from c in cj.DefaultIfEmpty()
                select new TopSpender
                {
                    Email = u.Email,
                    TotalPaid = u.TotalPaid,
                    Credite = u.Credite,
                    CreditConsum = u.CreditConsum,
                    UserType = u.UserType,
                    ClinicName = c != null ? c.Name : null
                })
                .Take(10)
                .ToListAsync();

            var dailyRaw = await _db.Purchases
                .Where(p => p.PurchasedAt >= cutoff30)
                .GroupBy(p => p.PurchasedAt.Date)
                .Select(g => new DailyRevenue
                {
                    Date = g.Key,
                    Amount = g.Sum(x => x.AmountEur),
                    Count = g.Count()
                })
                .ToListAsync();

            // Fill missing days with 0 for a continuous chart
            var daily = Enumerable.Range(0, 30)
                .Select(i => cutoff30.Date.AddDays(i))
                .Select(d => dailyRaw.FirstOrDefault(x => x.Date == d) ?? new DailyRevenue { Date = d })
                .OrderBy(x => x.Date)
                .ToList();

            // -----------------------------------------------------------------
            // AI USAGE WIDGET — last 30 days, reads from the dedicated
            // AiUsageLogs table (populated from BOTH B2C and CAM paths).
            // Includes ALL calls that actually hit Gemini (success/error/
            // rejected), so token-consuming failures are visible too.
            // Grouped by (Source, ModelUsed) so we can render TWO side-by-side
            // doughnuts (one for B2C, one for CAM) — the dashboard now shows
            // exactly how much Gemini cost comes from individual users vs
            // clinic batches, which informs B2B pricing decisions.
            // Resettable via the "Reset AI counters" button on the dashboard.
            // -----------------------------------------------------------------
            var aiRaw = await _db.AiUsageLogs
                .AsNoTracking()
                .Where(h => h.CreatedAt >= cutoff30
                         // Exclude bookkeeping rows written by retry catch blocks
                         // (status="transient_error", 0 tokens). They have no cost
                         // and would otherwise inflate the B2C vs CAM doughnut and
                         // the per-model usage breakdown with non-billable rows.
                         // The Reliability widget below has its OWN query that
                         // explicitly INCLUDES them.
                         && h.Status != "transient_error")
                .GroupBy(h => new { h.Source, h.ModelUsed })
                .Select(g => new
                {
                    g.Key.Source,
                    g.Key.ModelUsed,
                    Count = g.Count(),
                    InputTokens = g.Sum(h => (long?)h.InputTokens) ?? 0L,
                    OutputTokens = g.Sum(h => (long?)h.OutputTokens) ?? 0L,
                })
                .ToListAsync();

            // Local helper: convert raw grouped rows into UI-ready ModelUsageRow
            // entries (with pretty short names + bootstrap badge colors + cost
            // resolved via GeminiPricing). Returns rows sorted by Count desc.
            List<ModelUsageRow> BuildRows(IEnumerable<dynamic> raw) => raw
                .Select(r =>
                {
                    string modelId = (string)(r.ModelUsed ?? "(unknown)");
                    var price = _pricing.Resolve(modelId);
                    var cost = price.ComputeCost((int)(long)r.InputTokens, (int)(long)r.OutputTokens);
                    var isPro = modelId.Contains("pro", StringComparison.OrdinalIgnoreCase);
                    var isFlash = modelId.Contains("flash", StringComparison.OrdinalIgnoreCase);
                    return new ModelUsageRow
                    {
                        ModelId = modelId,
                        ShortName = isPro ? "Pro" : isFlash ? "Flash" : modelId,
                        Count = (int)r.Count,
                        InputTokens = (long)r.InputTokens,
                        OutputTokens = (long)r.OutputTokens,
                        EstimatedCostUsd = cost,
                        BadgeClass = isPro ? "bg-warning text-dark"
                                    : isFlash ? "bg-success"
                                    : "bg-secondary",
                    };
                })
                .OrderByDescending(r => r.Count)
                .ToList();

            // Split the raw rows by Source and build per-Source breakdowns.
            var b2cRaw = aiRaw.Where(r => string.Equals(r.Source, "B2C", StringComparison.OrdinalIgnoreCase));
            var camRaw = aiRaw.Where(r => string.Equals(r.Source, "CAM", StringComparison.OrdinalIgnoreCase));

            var b2cRows = BuildRows(b2cRaw);
            var camRows = BuildRows(camRaw);

            var b2c = new AiUsageBreakdown
            {
                Rows = b2cRows,
                TotalCalls = b2cRows.Sum(r => r.Count),
                TotalCostUsd = b2cRows.Sum(r => r.EstimatedCostUsd),
            };
            var cam = new AiUsageBreakdown
            {
                Rows = camRows,
                TotalCalls = camRows.Sum(r => r.Count),
                TotalCostUsd = camRows.Sum(r => r.EstimatedCostUsd),
            };

            // Per-breakdown fallback (Pro share within that Source) — useful
            // to detect whether Flash congestion hits one path more than the
            // other (e.g. clinics tend to hammer it harder than individuals).
            b2c.FallbackRatioPct = b2c.TotalCalls > 0
                ? 100.0 * b2cRows.Where(r => r.ShortName == "Pro").Sum(r => r.Count) / b2c.TotalCalls
                : 0.0;
            cam.FallbackRatioPct = cam.TotalCalls > 0
                ? 100.0 * camRows.Where(r => r.ShortName == "Pro").Sum(r => r.Count) / cam.TotalCalls
                : 0.0;

            // Combined header totals (used in the card-header summary line).
            var totalCost = b2c.TotalCostUsd + cam.TotalCostUsd;
            var totalCalls = b2c.TotalCalls + cam.TotalCalls;
            var proCalls = b2cRows.Where(r => r.ShortName == "Pro").Sum(r => r.Count)
                         + camRows.Where(r => r.ShortName == "Pro").Sum(r => r.Count);
            var fallbackPct = totalCalls > 0 ? (100.0 * proCalls / totalCalls) : 0.0;

            b2c.ShareOfCombinedPct = totalCost > 0 ? (double)(b2c.TotalCostUsd / totalCost) * 100.0 : 0.0;
            cam.ShareOfCombinedPct = totalCost > 0 ? (double)(cam.TotalCostUsd / totalCost) * 100.0 : 0.0;

            // -----------------------------------------------------------------
            // RELIABILITY — per-model success/error breakdown over last 30 days.
            // We query AiUsageLogs grouped by (ModelUsed, Status) so we can show
            // the admin which model is degrading. High error rate on Flash is the
            // typical signal that Google congestion is hitting us; the admin can
            // then temporarily flip Model = "gemini-2.5-pro" in appsettings.json.
            // -----------------------------------------------------------------
            var reliabilityRaw = await _db.AiUsageLogs
                .AsNoTracking()
                .Where(h => h.CreatedAt >= cutoff30)
                .GroupBy(h => new { h.ModelUsed, h.Status })
                .Select(g => new { g.Key.ModelUsed, g.Key.Status, Count = g.Count() })
                .ToListAsync();

            var errorRates = reliabilityRaw
                .GroupBy(r => r.ModelUsed)
                .Select(g =>
                {
                    string modelId = g.Key ?? "(unknown)";
                    int success   = g.Where(x => x.Status == "success").Sum(x => x.Count);
                    int errors    = g.Where(x => x.Status == "error").Sum(x => x.Count);
                    int transient = g.Where(x => x.Status == "transient_error").Sum(x => x.Count);
                    int rejected  = g.Where(x => x.Status == "rejected").Sum(x => x.Count);
                    int total     = success + errors + transient + rejected;
                    // Both hard errors AND transient retries count toward the rate —
                    // a model that needs 4 retries to succeed is "unreliable" even if
                    // the user eventually got a result. Rejected rows are intentional
                    // refusals (non-medical PDF) so we exclude them from the rate.
                    double rate  = total > rejected ? 100.0 * (errors + transient) / total : 0.0;
                    string color = rate < 5  ? "success"
                                 : rate < 15 ? "warning"
                                 :             "danger";
                    var isPro   = modelId.Contains("pro",   StringComparison.OrdinalIgnoreCase);
                    var isFlash = modelId.Contains("flash", StringComparison.OrdinalIgnoreCase);
                    return new ModelErrorRateRow
                    {
                        ModelId = modelId,
                        ShortName = isPro ? "Pro" : isFlash ? "Flash" : modelId,
                        Total = total,
                        Success = success,
                        Errors = errors,
                        Transient = transient,
                        Rejected = rejected,
                        ErrorRatePct = rate,
                        BadgeColor = color
                    };
                })
                .OrderByDescending(r => r.Total)
                .ToList();

            // Last 5 distinct error messages — fast diagnosis without DB access.
            // Includes both final errors and transient retry failures, because the
            // transient ones are exactly what the admin needs to see when Flash
            // starts hiccupping on 503s.
            var recentErrors = await _db.AiUsageLogs
                .AsNoTracking()
                .Where(h => h.CreatedAt >= cutoff30
                         && (h.Status == "error" || h.Status == "transient_error")
                         && h.ErrorMessage != null)
                .OrderByDescending(h => h.CreatedAt)
                .Take(5)
                .Select(h => new RecentErrorRow
                {
                    CreatedAtUtc = h.CreatedAt,
                    Source = h.Source,
                    ModelId = h.ModelUsed,
                    Message = h.ErrorMessage!
                })
                .ToListAsync();

            var vm = new AdminDashboardViewModel
            {
                TotalUsers = totalUsers,
                PayingUsers = payingUsers,
                ActiveUsers = activeUsers,
                BlockedUsers = blockedUsers,
                NewUsersLast7Days = newUsers7,
                TotalCreditsPurchased = totalBought,
                TotalCreditsConsumed = totalConsumed,
                TotalCreditsRemaining = totalRemaining,
                TotalBonusGranted = totalBonusGranted,
                TotalBonusConsumed = totalBonusConsumed,
                TotalBonusRemaining = totalBonusRemaining,
                TotalRevenueEur = totalRevenue,
                RevenueLast30DaysEur = revenue30,
                PurchasesLast30Days = purchases30,
                ActivePromoCodes = activePromos,
                TopSpenders = topSpenders,
                RevenueChart = daily,
                AiUsageB2C = b2c,
                AiUsageCam = cam,
                AiCost30DaysUsd = totalCost,
                AiFallbackRatioPct = fallbackPct,
                ErrorRates = errorRates,
                RecentErrors = recentErrors,
            };

            return View(vm);
        }

        // =====================================================================
        //  Infrastructure diagnostics — is the plumbing earning its keep?
        //  Gemini quota, the durable interpretation queue and both levels of
        //  the LOINC cache, on one page. Read-only.
        // =====================================================================
        [HttpGet]
        public async Task<IActionResult> Diagnostics(
            [FromServices] GeminiRateLimiter rateLimiter,
            [FromServices] IOptions<InterpretationQueueSettings> queueSettings)
        {
            var m = new InfrastructureDiagnosticsViewModel();

            // ---- Gemini quota (this instance's memory) ----
            var cfg = _geminiSettings.RateLimit ?? new GeminiRateLimitSettings();
            var s = rateLimiter.Stats();
            m.QuotaEnabled = cfg.Enabled;
            // What THIS instance may use, which is the number the counter next
            // to it is compared against; the project quota is shown separately.
            m.RequestsPerMinute = cfg.EffectiveRequestsPerMinute;
            m.MaxConcurrentCalls = cfg.EffectiveMaxConcurrentCalls;
            m.ProjectRequestsPerMinute = cfg.RequestsPerMinute;
            m.InstanceCount = Math.Max(1, cfg.InstanceCount);
            m.CallsInLastMinute = s.InLastMinute;
            m.TotalCalls = s.Calls;
            m.ThrottledCalls = s.Throttled;
            m.TotalWaitMs = s.WaitMs;
            m.Rejections = s.Rejections;
            m.CoolingDown = s.CoolingDown;

            // ---- Durable queue ----
            var now = DateTime.UtcNow;
            m.QueueMaxConcurrent = queueSettings.Value.MaxConcurrent;
            var jobs = await _db.InterpretationJobs.AsNoTracking()
                .OrderBy(j => j.EnqueuedAt)
                .Take(50)
                .Select(j => new InfrastructureDiagnosticsViewModel.JobRow
                {
                    HistoryId = j.HistoryId,
                    UserEmail = j.UserEmail,
                    Status = j.Status,
                    Attempts = j.Attempts,
                    EnqueuedAt = j.EnqueuedAt,
                    LeaseUntil = j.LeaseUntil,
                    Owner = j.Owner
                })
                .ToListAsync();
            m.Jobs = jobs;
            m.JobsQueued = jobs.Count(j => j.Status == "queued");
            m.JobsRunning = jobs.Count(j => j.Status == "running");
            m.JobsRetried = jobs.Count(j => j.Attempts > 1);
            m.JobsStale = jobs.Count(j => j.Status == "running"
                                          && (j.LeaseUntil == null || j.LeaseUntil < now));
            m.OldestJobEnqueuedAt = jobs.Count > 0 ? jobs.Min(j => j.EnqueuedAt) : null;

            // ---- LOINC mapping cache (SQL) ----
            var cacheCfg = _loincSettings.Cache ?? new LoincMatchCacheSettings();
            m.LoincCacheEnabled = cacheCfg.Enabled;
            m.PipelineVersion = string.IsNullOrWhiteSpace(cacheCfg.PipelineVersion)
                ? "v1" : cacheCfg.PipelineVersion.Trim();

            var cacheRows = _db.LoincMatchCache.AsNoTracking();
            m.MappingsCurrentVersion = await cacheRows
                .CountAsync(e => e.PipelineVersion == m.PipelineVersion);
            m.MappingsOtherVersions = await cacheRows
                .CountAsync(e => e.PipelineVersion != m.PipelineVersion);
            m.MappingReuses = await cacheRows
                .Where(e => e.PipelineVersion == m.PipelineVersion)
                .SumAsync(e => (long)e.HitCount);
            m.LastMappingLearnedAt = await cacheRows
                .Where(e => e.PipelineVersion == m.PipelineVersion)
                .OrderByDescending(e => e.CreatedAt)
                .Select(e => (DateTime?)e.CreatedAt)
                .FirstOrDefaultAsync();
            m.TopMappings = await cacheRows
                .Where(e => e.PipelineVersion == m.PipelineVersion)
                .OrderByDescending(e => e.HitCount)
                .ThenBy(e => e.TestName)
                .Take(15)
                .Select(e => new InfrastructureDiagnosticsViewModel.MappingRow
                {
                    TestName = e.TestName,
                    Unit = e.Unit,
                    LoincCode = e.LoincCode,
                    HitCount = e.HitCount
                })
                .ToListAsync();

            var vocab = await _db.LoincVocabulary.AsNoTracking()
                .OrderBy(v => v.Id).FirstOrDefaultAsync();
            m.VocabularyPhrases = vocab?.PhraseCount ?? 0;
            m.VocabularyFetchedAt = vocab?.FetchedAt;

            // ---- LOINC service (its own in-process cache) ----
            try
            {
                var http = _httpClientFactory.CreateClient();
                http.BaseAddress = new Uri(_loincSettings.BaseUrl);
                http.Timeout = TimeSpan.FromSeconds(3);
                var stats = await http.GetFromJsonAsync<Dictionary<string, double>>("/loinc/cache");
                if (stats != null)
                {
                    m.ServiceReachable = true;
                    m.ServiceCacheSize = (int)stats.GetValueOrDefault("size");
                    m.ServiceCacheCapacity = (int)stats.GetValueOrDefault("capacity");
                    m.ServiceCacheHits = (long)stats.GetValueOrDefault("hits");
                    m.ServiceCacheMisses = (long)stats.GetValueOrDefault("misses");
                    m.ServiceCacheHitRate = stats.GetValueOrDefault("hit_rate_pct");
                }
            }
            catch (Exception ex)
            {
                _logger.LogInformation(ex,
                    "Diagnostics: the LOINC service did not answer (it may simply be stopped).");
            }

            return View(m);
        }

        // =====================================================================
        //  "Struct Limbi" — registrations by UI language (only accounts created
        //  since RegistrationLanguage exists; older ones are grouped as "unknown").
        // =====================================================================
        [HttpGet]
        public async Task<IActionResult> LanguageStats()
        {
            var groups = await _db.Users.AsNoTracking()
                .GroupBy(u => u.RegistrationLanguage ?? "")
                .Select(g => new { Lang = g.Key, Count = g.Count() })
                .ToListAsync();

            var total = groups.Sum(g => g.Count);
            var known = groups.Where(g => g.Lang != "").Sum(g => g.Count);
            var vm = new AdminLanguageStatsViewModel
            {
                TotalUsers = total,
                KnownUsers = known,
                UnknownUsers = total - known,
                Rows = groups.Where(g => g.Lang != "")
                    .OrderByDescending(g => g.Count).ThenBy(g => g.Lang)
                    .Select(g => new AdminLanguageStatsViewModel.Row
                    {
                        Language = g.Lang.ToUpperInvariant(),
                        Count = g.Count,
                        PercentOfKnown = known == 0 ? 0 : Math.Round(100.0 * g.Count / known, 1),
                        PercentOfTotal = total == 0 ? 0 : Math.Round(100.0 * g.Count / total, 1)
                    }).ToList()
            };
            return View(vm);
        }

        // =====================================================================
        //  Performance panel — where do the minutes of an interpretation go?
        //  Reads the per-stage timings persisted by StageTimer on each history
        //  row. Purely diagnostic: no writes, no side effects.
        // =====================================================================
        [HttpGet]
        public async Task<IActionResult> Performance(int take = 20)
        {
            take = Math.Clamp(take, 5, 100);

            var rows = await _db.InterpretationHistories.AsNoTracking()
                .Where(h => h.StageTimingsJson != null)
                .OrderByDescending(h => h.Id)
                .Take(take)
                .Select(h => new
                {
                    h.Id,
                    h.CreatedAt,
                    h.UserEmail,
                    h.OriginalFileName,
                    h.Status,
                    h.ModelUsed,
                    h.DurationMs,
                    h.StageTimingsJson,
                    h.InputTokens,
                    h.OutputTokens
                })
                .ToListAsync();

            var vm = new InterpretationPerformanceViewModel
            {
                Rows = rows.Select(r => new InterpretationPerformanceViewModel.Row
                {
                    HistoryId = r.Id,
                    CreatedAt = r.CreatedAt,
                    UserEmail = r.UserEmail,
                    FileName = r.OriginalFileName,
                    Status = r.Status,
                    ModelUsed = r.ModelUsed,
                    TotalMs = r.DurationMs ?? 0,
                    InputTokens = r.InputTokens,
                    OutputTokens = r.OutputTokens,
                    Stages = StageTimer.Parse(r.StageTimingsJson)
                }).ToList()
            };

            if (vm.Rows.Count > 0)
            {
                foreach (var stage in vm.StageOrder)
                {
                    var vals = vm.Rows
                        .Where(r => r.Stages.ContainsKey(stage))
                        .Select(r => r.Stages[stage])
                        .ToList();
                    if (vals.Count > 0)
                        vm.AverageByStage[stage] = (long)vals.Average();
                }
                vm.AverageTotalMs = (long)vm.Rows.Average(r => r.TotalMs);
            }

            // Split-pipeline cost breakdown: each stage runs on its own model, so
            // each stage is priced with its own tariff.
            vm.SplitModelA = _geminiSettings.ExtractorModel;
            vm.SplitModelB = _geminiSettings.ExplainModel;
            vm.SplitModelC = _geminiSettings.NarrativeModel;

            var priceA = _pricing.Resolve(vm.SplitModelA);
            var priceB = _pricing.Resolve(vm.SplitModelB);
            var priceC = _pricing.Resolve(vm.SplitModelC);

            foreach (var r in vm.Rows.Where(r => r.IsSplit))
            {
                r.CostAUsd = priceA.ComputeCost(r.StageAIn, r.StageAOut);
                r.CostBUsd = priceB.ComputeCost(r.StageBIn, r.StageBOut);
                r.CostCUsd = priceC.ComputeCost(r.StageCIn, r.StageCOut);
                r.CostSweepUsd = priceA.ComputeCost(r.SweepIn, r.SweepOut);
            }

            // Monolithic rows: priced from their own token counts and their own
            // model, so time AND money can be compared side by side.
            foreach (var r in vm.Rows.Where(r => !r.IsSplit))
            {
                var price = _pricing.Resolve(r.ModelUsed ?? _geminiSettings.Model);
                r.CostMonoUsd = price.ComputeCost(r.InputTokens ?? 0, r.OutputTokens ?? 0);
            }

            return View(vm);
        }

        // =====================================================================
        //  Users list + search
        // =====================================================================
        [HttpGet]
        public async Task<IActionResult> Users(string? q = null, string? type = null, int page = 1)
        {
            const int pageSize = 25;
            page = Math.Max(1, page);

            // Normalize the type filter so the view can reuse it for the
            // active-button highlight without re-parsing.
            var typeFilter = (type ?? "all").Trim().ToLowerInvariant();
            if (typeFilter != "individual" && typeFilter != "clinic" && typeFilter != "cabinet")
                typeFilter = "all";

            IQueryable<User> query = _db.Users.OrderByDescending(u => u.DataC);
            if (!string.IsNullOrWhiteSpace(q))
            {
                var needle = q.Trim().ToLower();
                query = query.Where(u => u.Email.ToLower().Contains(needle));
            }
            if (typeFilter == "individual")
            {
                query = query.Where(u => u.UserType == "Individual" || u.UserType == null);
            }
            else if (typeFilter == "clinic")
            {
                query = query.Where(u => u.UserType == "Clinic");
            }
            else if (typeFilter == "cabinet")
            {
                query = query.Where(u => u.UserType == "Cabinet");
            }

            var total = await query.CountAsync();
            var users = await query
                .Skip((page - 1) * pageSize)
                .Take(pageSize)
                .ToListAsync();

            var list = await EnrichUsersAsync(users);

            ViewBag.Query = q;
            ViewBag.Type = typeFilter;
            ViewBag.Page = page;
            ViewBag.PageSize = pageSize;
            ViewBag.Total = total;
            ViewBag.TotalPages = (int)Math.Ceiling((double)total / pageSize);

            return View(list);
        }

        // =====================================================================
        //  Admin → Users → "view this user's profiles / patients"
        //
        //  Single endpoint that renders:
        //    * family Profiles  — for Individual users
        //    * ClinicPatients   — for Clinic users
        //  The view uses a unified row shape (AdminProfileRow) so the same
        //  table layout works for both flavours.
        // =====================================================================
        [HttpGet]
        public async Task<IActionResult> UserProfiles(string email)
        {
            if (string.IsNullOrWhiteSpace(email))
                return RedirectToAction(nameof(Users));

            var e = email.Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == e);
            if (user == null)
            {
                TempData["ErrorMessage"] = "User not found.";
                return RedirectToAction(nameof(Users));
            }

            var vm = new AdminUserProfilesViewModel { User = user };
            var isClinic = string.Equals(user.UserType, "Clinic", StringComparison.OrdinalIgnoreCase);

            if (isClinic)
            {
                var clinic = await _db.Clinics.FirstOrDefaultAsync(c => c.UserEmail == e);
                vm.ClinicName = clinic?.Name;
                vm.ClinicId = clinic?.Id;

                if (clinic != null)
                {
                    var patients = await _db.ClinicPatients
                        .Where(p => p.ClinicId == clinic.Id)
                        .OrderByDescending(p => p.CreatedAt)
                        .ToListAsync();

                    vm.Rows = patients.Select(p => new AdminProfileRow
                    {
                        Name = p.Name,
                        Subtitle = p.Email,
                        CreatedAt = p.CreatedAt,
                        IsDefault = false
                    }).ToList();
                }
            }
            else
            {
                var profiles = await _db.Profiles
                    .Where(p => p.UserEmail == e)
                    .OrderByDescending(p => p.IsDefault)
                    .ThenBy(p => p.CreatedAt)
                    .ToListAsync();

                vm.Rows = profiles.Select(p => new AdminProfileRow
                {
                    Name = p.Name,
                    Subtitle = string.IsNullOrWhiteSpace(p.Relationship) ? p.Gender : p.Relationship,
                    CreatedAt = p.CreatedAt,
                    IsDefault = p.IsDefault
                }).ToList();
            }

            return View(vm);
        }

        // =====================================================================
        //  User detail
        // =====================================================================
        [HttpGet]
        public async Task<IActionResult> UserDetail(string email)
        {
            if (string.IsNullOrWhiteSpace(email))
                return RedirectToAction(nameof(Users));

            var e = email.Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == e);
            if (user == null)
            {
                TempData["ErrorMessage"] = "User not found.";
                return RedirectToAction(nameof(Users));
            }

            var purchases = await _db.Purchases
                .Where(p => p.UserEmail == e)
                .OrderByDescending(p => p.PurchasedAt)
                .ToListAsync();

            var history = await _db.InterpretationHistories
                .Where(h => h.UserEmail == e)
                .OrderByDescending(h => h.CreatedAt)
                .Take(50)
                .ToListAsync();

            // For Clinic accounts, the real "history" lives in the CAM tables:
            // ClinicBatchRun (one row per "Lansează Lot" run) and ClinicPatients
            // (cumulative patient roster). Fetch them so the admin sees a
            // complete picture instead of an empty "Interpretation history" box.
            List<ClinicBatchRun> batchRuns = new();
            int clinicPatientsCount = 0;
            string? clinicName = null;
            if (string.Equals(user.UserType, "Clinic", StringComparison.OrdinalIgnoreCase))
            {
                var clinic = await _db.Clinics.FirstOrDefaultAsync(c => c.UserEmail == e);
                if (clinic != null)
                {
                    clinicName = clinic.Name;
                    clinicPatientsCount = await _db.ClinicPatients.CountAsync(p => p.ClinicId == clinic.Id);
                    batchRuns = await _db.ClinicBatchRuns
                        .Where(b => b.ClinicId == clinic.Id)
                        .OrderByDescending(b => b.StartedAt)
                        .Take(50)
                        .ToListAsync();
                }
            }

            ViewBag.Purchases = purchases;
            ViewBag.History = history;
            ViewBag.BatchRuns = batchRuns;
            ViewBag.ClinicPatientsCount = clinicPatientsCount;
            ViewBag.ClinicName = clinicName;
            return View(user);
        }

        // =====================================================================
        //  Give free credits (manual)
        // =====================================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> GiveCredits(string email, int credits, string? reason)
        {
            if (credits <= 0 || credits > 1000)
            {
                TempData["ErrorMessage"] = "Credits must be between 1 and 1000.";
                return RedirectToAction(nameof(UserDetail), new { email });
            }

            var e = (email ?? string.Empty).Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == e);
            if (user == null)
            {
                TempData["ErrorMessage"] = "User not found.";
                return RedirectToAction(nameof(Users));
            }

            user.BonusCredits += credits;
            await _db.SaveChangesAsync();

            _logger.LogInformation("Admin gave {Credits} bonus credits to {Email}. Reason: {Reason}",
                credits, e, reason ?? "(none)");
            TempData["SuccessMessage"] = $"Added {credits} BONUS credits to {e}.";
            return RedirectToAction(nameof(UserDetail), new { email = e });
        }

        // =====================================================================
        //  Reset password for a user (sends new random password by email)
        // =====================================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetUserPassword(string email)
        {
            var e = (email ?? string.Empty).Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == e);
            if (user == null)
            {
                TempData["ErrorMessage"] = "User not found.";
                return RedirectToAction(nameof(Users));
            }

            var newPassword = PasswordGenerator.GenerateStrong(12);
            user.Parola = BCrypt.Net.BCrypt.HashPassword(newPassword);
            user.PasswordResetToken = null;
            user.PasswordResetTokenExpiry = null;
            await _db.SaveChangesAsync();

            try
            {
                var subject = "MyMedicalApp.NET - Your password has been reset by an administrator";
                var body = $@"<div style='font-family:Arial;max-width:600px;margin:0 auto;padding:20px;'>
<h2 style='color:#0d47a1;'>MyMedicalApp.NET</h2>
<p>Hello,</p>
<p>Your password has been reset by an administrator.</p>
<p>Your new temporary password is:</p>
<div style='background:#f8f9fa;border:2px solid #0d47a1;border-radius:10px;padding:20px;text-align:center;margin:24px 0;'>
  <span style='font-family:monospace;font-size:24px;font-weight:bold;color:#0d47a1;letter-spacing:2px;'>
    {System.Net.WebUtility.HtmlEncode(newPassword)}
  </span>
</div>
<p>Please log in with this password and change it immediately from your account settings.</p>
<hr/><p style='color:#6c757d;font-size:0.9em;'>MyMedicalApp.NET - your medical analysis interpreter.</p>
</div>";
                await _emailService.SendEmailAsync(e, subject, body);
                TempData["SuccessMessage"] = $"New password emailed to {e}.";
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to email new password to {Email}", e);
                TempData["ErrorMessage"] = $"Password was reset but email failed: {ex.Message}";
            }

            return RedirectToAction(nameof(UserDetail), new { email = e });
        }

        // =====================================================================
        //  Delete user (and all related data)
        // =====================================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteUser(string email)
        {
            var e = (email ?? string.Empty).Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == e);
            if (user == null)
            {
                TempData["ErrorMessage"] = "User not found.";
                return RedirectToAction(nameof(Users));
            }

            // Safety: do not allow deleting an admin account
            if (user.IsAdmin)
            {
                TempData["ErrorMessage"] = "Cannot delete an admin account.";
                return RedirectToAction(nameof(UserDetail), new { email = e });
            }

            // Never delete under running work: the workers would write into rows that are gone.
            var clinicForCheck = await _db.Clinics.AsNoTracking().FirstOrDefaultAsync(c => c.UserEmail == e);
            bool busy = await _db.InterpretationHistories.AnyAsync(h => h.UserEmail == e
                            && (h.Status == "processing" || h.Status == "queued"))
                        || await _db.InterpretationJobs.AnyAsync(j => j.UserEmail == e)
                        || (clinicForCheck != null && await _db.ClinicBatchRuns.AnyAsync(b => b.ClinicId == clinicForCheck.Id
                            && (b.Status == "Running" || b.Status == "Queued")));
            if (busy)
            {
                TempData["ErrorMessage"] = "This user has an interpretation or a CAM batch in progress. Try again after it finishes.";
                return RedirectToAction(nameof(UserDetail), new { email = e });
            }

            // ---- Cascade-delete ALL related rows so no orphan footprint
            //      remains in the database after the user is gone.
            //
            // Common to both audiences:
            _db.Purchases.RemoveRange(_db.Purchases.Where(p => p.UserEmail == e));
            _db.InterpretationHistories.RemoveRange(_db.InterpretationHistories.Where(h => h.UserEmail == e));

            // Individual: family profiles in dbo.Profiles
            _db.Profiles.RemoveRange(_db.Profiles.Where(p => p.UserEmail == e));

            // Referral rows: otherwise a re-registered account with the same e-mail inherits the old reward.
            _db.ReferralRewards.RemoveRange(_db.ReferralRewards.Where(r => r.ReferredEmail == e || r.ReferrerEmail == e));

            // Clinic: the clinic row + every CAM artefact attached to its ClinicId.
            // We resolve ClinicId once and then remove from every CAM table.
            var clinic = await _db.Clinics.FirstOrDefaultAsync(c => c.UserEmail == e);
            if (clinic != null)
            {
                var cid = clinic.Id;
                _db.ClinicBatchErrors.RemoveRange(
                    _db.ClinicBatchErrors.Where(x => _db.ClinicBatchRuns
                        .Where(r => r.ClinicId == cid).Select(r => r.Id).Contains(x.BatchRunId)));
                _db.ClinicBatchRuns.RemoveRange(_db.ClinicBatchRuns.Where(b => b.ClinicId == cid));
                _db.ClinicAnalyses.RemoveRange(_db.ClinicAnalyses.Where(a => a.ClinicId == cid));
                _db.ClinicPatients.RemoveRange(_db.ClinicPatients.Where(p => p.ClinicId == cid));
                _db.ClinicPdfOverrides.RemoveRange(_db.ClinicPdfOverrides.Where(o => o.ClinicId == cid));
                _db.ClinicBatchClaims.RemoveRange(
                    _db.ClinicBatchClaims.Where(x => _db.ClinicBatchRuns
                        .Where(r => r.ClinicId == cid).Select(r => r.Id).Contains(x.BatchRunId)));
                _db.Clinics.Remove(clinic);
            }

            _db.Users.Remove(user);
            await _db.SaveChangesAsync();

            // Keep the AI cost statistics, but without the person's e-mail.
            await _db.AiUsageLogs.Where(l => l.UserEmail == e)
                .ExecuteUpdateAsync(s => s.SetProperty(l => l.UserEmail, (string?)null));

            // CAM files (uploaded PDFs, sent PDFs, summaries, errors). Best effort:
            // the database deletion above is already final, storage errors are only logged.
            int filesDeleted = 0, fileErrors = 0;
            if (clinic != null)
            {
                foreach (var folder in Enum.GetValues<CamFolder>())
                {
                    try
                    {
                        foreach (var f in await _camFiles.ListAsync(clinic, folder))
                        {
                            try
                            {
                                if (await _camFiles.DeleteAsync(clinic, folder, f.Name)) filesDeleted++;
                            }
                            catch (Exception ex)
                            {
                                fileErrors++;
                                _logger.LogWarning(ex, "DeleteUser {Email}: could not delete CAM file {Folder}/{Name}", e, folder, f.Name);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        fileErrors++;
                        _logger.LogWarning(ex, "DeleteUser {Email}: could not list CAM folder {Folder}", e, folder);
                    }
                }
            }

            _logger.LogWarning("Admin deleted user {Email} (and all related purchases/history/profiles/CAM data).", e);
            TempData["SuccessMessage"] = clinic == null
                ? $"User {e} and all related data were deleted."
                : $"User {e} and all related data were deleted ({filesDeleted} CAM files removed"
                  + (fileErrors > 0 ? $", {fileErrors} could not be removed - see logs" : "") + ").";
            return RedirectToAction(nameof(Users));
        }

        // =====================================================================
        //  Block / Unblock user
        // =====================================================================
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ToggleBlock(string email)
        {
            var e = (email ?? string.Empty).Trim().ToLowerInvariant();
            var user = await _db.Users.FirstOrDefaultAsync(u => u.Email == e);
            if (user == null)
            {
                TempData["ErrorMessage"] = "User not found.";
                return RedirectToAction(nameof(Users));
            }

            // Don't allow blocking an admin (safety)
            if (user.IsAdmin && !user.IsBlocked)
            {
                TempData["ErrorMessage"] = "Cannot block an admin account.";
                return RedirectToAction(nameof(UserDetail), new { email = e });
            }

            user.IsBlocked = !user.IsBlocked;
            await _db.SaveChangesAsync();

            TempData["SuccessMessage"] = user.IsBlocked
                ? $"{e} is now blocked."
                : $"{e} is unblocked.";
            return RedirectToAction(nameof(UserDetail), new { email = e });
        }

        // =====================================================================
        //  Bulk email  (with filter)
        // =====================================================================
        [HttpGet]
        public async Task<IActionResult> SendEmail(string filter = "all")
        {
            var recipients = await ResolveRecipients(filter, null);
            // Recent jobs, so the admin can watch a send that is still running
            // in the background instead of staring at a spinning request.
            await LoadRecentJobsAsync();
            if (filter == "selected") ViewBag.AllUsers = await PickableUsersAsync();
            return View(new BulkEmailViewModel
            {
                Filter = filter,
                RecipientsCount = recipients.Count
            });
        }

        // Clinic name + profile/patient counts for a list of users (3 batched queries, no N+1).
        private async Task<List<UserListItem>> EnrichUsersAsync(List<User> users)
        {
            // Enrich the paginated page with clinic name + profile counts.
            // We use batched lookups (3 small queries) to avoid N+1 on the
            // 25-row page — the admin list is bounded so this stays cheap.
            var emails = users.Select(u => u.Email).ToList();

            // Clinics indexed by UserEmail (lowercase) — UserEmail has a
            // unique index, so at most one row per user.
            var clinicsByEmail = await _db.Clinics
                .Where(c => emails.Contains(c.UserEmail))
                .Select(c => new { c.UserEmail, c.Id, c.Name })
                .ToDictionaryAsync(c => c.UserEmail, c => new { c.Id, c.Name });

            // Family profiles per email (for Individual users).
            var profileCountsByEmail = await _db.Profiles
                .Where(p => emails.Contains(p.UserEmail))
                .GroupBy(p => p.UserEmail)
                .Select(g => new { Email = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.Email, g => g.Count);

            // Clinic patients per ClinicId (for Clinic users).
            var clinicIds = clinicsByEmail.Values.Select(c => c.Id).ToList();
            var patientCountsByClinicId = await _db.ClinicPatients
                .Where(p => clinicIds.Contains(p.ClinicId))
                .GroupBy(p => p.ClinicId)
                .Select(g => new { ClinicId = g.Key, Count = g.Count() })
                .ToDictionaryAsync(g => g.ClinicId, g => g.Count);

            return users.Select(u =>
            {
                clinicsByEmail.TryGetValue(u.Email, out var clinic);
                int profilesCount;
                if (string.Equals(u.UserType, "Clinic", StringComparison.OrdinalIgnoreCase) && clinic != null)
                {
                    patientCountsByClinicId.TryGetValue(clinic.Id, out profilesCount);
                }
                else
                {
                    profileCountsByEmail.TryGetValue(u.Email, out profilesCount);
                }

                return new UserListItem
                {
                    User = u,
                    ClinicName = clinic?.Name,
                    ProfilesCount = profilesCount
                };
            }).ToList();

        }

        private async Task<List<UserListItem>> PickableUsersAsync() =>
            await EnrichUsersAsync(await _db.Users.AsNoTracking().OrderByDescending(u => u.DataC).ToListAsync());

        private static readonly string[] BulkAllowedExt =
            { ".pdf", ".jpg", ".jpeg", ".png", ".gif", ".webp", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt" };
        private const int BulkMaxFiles = 5;
        private const long BulkMaxTotalBytes = 10L * 1024 * 1024;

        [HttpPost]
        [ValidateAntiForgeryToken]
        [RequestSizeLimit(12L * 1024 * 1024)]
        [RequestFormLimits(MultipartBodyLengthLimit = 12L * 1024 * 1024)]
        public async Task<IActionResult> SendEmail(BulkEmailViewModel model)
        {
            var selectedLines = string.Join("\n", model.SelectedEmails ?? new());
            async Task<IActionResult> Back(string? error)
            {
                if (error != null) TempData["ErrorMessage"] = error;
                model.RecipientsCount = (await ResolveRecipients(model.Filter, selectedLines)).Count;
                await LoadRecentJobsAsync();
                if (model.Filter == "selected") ViewBag.AllUsers = await PickableUsersAsync();
                return View(model);
            }

            if (!ModelState.IsValid) return await Back(null);

            var files = (model.Attachments ?? new()).Where(f => f != null && f.Length > 0).ToList();
            if (files.Count > BulkMaxFiles) return await Back($"At most {BulkMaxFiles} attachments.");
            if (files.Sum(f => f.Length) > BulkMaxTotalBytes) return await Back("Attachments are larger than 10 MB in total.");
            var badFile = files.FirstOrDefault(f => !BulkAllowedExt.Contains(Path.GetExtension(f.FileName).ToLowerInvariant()));
            if (badFile != null) return await Back($"File type not allowed: {Path.GetFileName(badFile.FileName)}");

            var recipients = await ResolveRecipients(model.Filter, selectedLines);
            model.RecipientsCount = recipients.Count;
            if (recipients.Count == 0)
                return await Back(model.Filter == "selected" ? "Tick at least one user." : "No recipients match the selected filter.");

            // June 2026: the sending loop used to live right here. With a few
            // hundred recipients the request passed Azure's 230-second limit and
            // died half way through, with no way to tell what had been sent.
            // Now we only queue the job; BulkEmailWorker does the sending and
            // keeps the counters on the row.
            var job = new BulkEmailJob
            {
                CreatedBy = HttpContext.Session.GetString("UserEmail") ?? "admin",
                Filter = model.Filter,
                SelectedEmails = model.Filter == "selected" ? string.Join("\n", recipients) : null,
                Subject = model.Subject,
                HtmlBody = model.HtmlBody,
                Total = recipients.Count,
                // Not claimable until the attachments are stored with it.
                Status = files.Count > 0 ? "draft" : "queued"
            };
            _db.BulkEmailJobs.Add(job);
            await _db.SaveChangesAsync();
            if (files.Count > 0)
            {
                foreach (var f in files)
                {
                    using var ms = new MemoryStream();
                    await f.CopyToAsync(ms);
                    _db.BulkEmailAttachments.Add(new BulkEmailAttachment
                    {
                        JobId = job.Id,
                        FileName = Path.GetFileName(f.FileName),
                        ContentType = string.IsNullOrWhiteSpace(f.ContentType) ? "application/octet-stream" : f.ContentType,
                        Content = ms.ToArray()
                    });
                }
                job.Status = "queued";
                await _db.SaveChangesAsync();
            }

            TempData["SuccessMessage"] =
                $"Queued: the email will be sent to {recipients.Count} users in the background" +
                (files.Count > 0 ? $" with {files.Count} attachment(s)" : "") + ". Progress is shown below.";
            return RedirectToAction(nameof(SendEmail), new { filter = model.Filter == "selected" ? "all" : model.Filter });
        }

        private async Task LoadRecentJobsAsync()
        {
            var jobs = await _db.BulkEmailJobs.AsNoTracking()
                .OrderByDescending(j => j.CreatedAt).ThenByDescending(j => j.Id)
                .Take(BulkEmailWorker.KeepJobs).ToListAsync();
            var ids = jobs.Select(j => j.Id).ToList();
            ViewBag.RecentJobs = jobs;
            ViewBag.JobFiles = (await _db.BulkEmailAttachments.AsNoTracking().Where(a => ids.Contains(a.JobId))
                    .OrderBy(a => a.Id).Select(a => new { a.JobId, a.FileName }).ToListAsync())
                .GroupBy(a => a.JobId).ToDictionary(g => g.Key, g => string.Join(", ", g.Select(x => x.FileName)));
        }

        private Task<List<string>> ResolveRecipients(string filter, string? selectedLines) =>
            BulkEmailWorker.ResolveRecipientsAsync(_db, filter, HttpContext.RequestAborted, selectedLines);

        // =====================================================================
        //  Discounts (Reduceri) — per-module discount level / purchase kill-switch
        // =====================================================================
        // =====================================================================
        //  Credit packages — editable price / credits / active for the 8 built-in packages
        // =====================================================================
        // ===== Admin → Modele AI: change / block Gemini models without a redeploy =====
        private const string AiOkPrefix = "AiOk:";

        [HttpGet]
        public async Task<IActionResult> AiModels([FromServices] AiModelConfigService ai)
        {
            var row = await _db.AiModelSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1);
            ViewBag.Row = row;
            ViewBag.Effective = ai.Compute(row);
            ViewBag.Defaults = ai.Defaults;
            ViewBag.History = await _db.AiModelSettingHistory.AsNoTracking().OrderByDescending(h => h.ChangedAt).Take(30).ToListAsync();
            var since = DateTime.UtcNow.AddDays(-7);
            ViewBag.Stats = await _db.AiUsageLogs.AsNoTracking().Where(l => l.CreatedAt >= since)
                .GroupBy(l => l.ModelUsed)
                .Select(g => new Tuple<string, int, int>(g.Key, g.Count(), g.Count(x => x.Status != "success")))
                .ToListAsync();
            var seen = await _db.AiUsageLogs.AsNoTracking().Where(l => l.CreatedAt >= DateTime.UtcNow.AddDays(-90))
                .Select(l => l.ModelUsed).Distinct().ToListAsync();
            ViewBag.Suggestions = new[] { "gemini-3.5-flash-lite", "gemini-3.5-flash", "gemini-3.1-pro-preview", "gemini-2.5-pro" }
                .Concat(seen).Where(m => !string.IsNullOrWhiteSpace(m) && m.StartsWith("gemini", StringComparison.OrdinalIgnoreCase))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            ViewBag.Redirects = AiModelWatch.Recent(TimeSpan.FromDays(7));
            return View();
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> TestAiModel([FromServices] AiModelConfigService ai, string model, string? thinkingLevel)
        {
            if (string.IsNullOrWhiteSpace(model) || model.Length > 80) return BadRequest();
            var r = await ai.TestAsync(model, thinkingLevel);
            if (r.Ok) HttpContext.Session.SetString(AiOkPrefix + r.Model.ToLowerInvariant(), DateTime.UtcNow.ToString("O"));
            return Json(r);
        }

        [HttpGet]
        public async Task<IActionResult> ListAiModels([FromServices] AiModelConfigService ai)
        {
            try { return Json(new { ok = true, models = await ai.ListGoogleModelsAsync() }); }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Listing Google models failed.");
                return Json(new { ok = false, models = Array.Empty<string>() });
            }
        }

        private bool AiTestedRecently(string model)
        {
            var v = HttpContext.Session.GetString(AiOkPrefix + model.Trim().ToLowerInvariant());
            return v != null && DateTime.UtcNow - DateTime.Parse(v, null, System.Globalization.DateTimeStyles.RoundtripKind) < TimeSpan.FromMinutes(60);
        }

        private async Task SnapshotAiAsync(string action)
        {
            var cur = await _db.AiModelSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1);
            _db.AiModelSettingHistory.Add(new AiModelSettingHistory
            {
                ChangedBy = HttpContext.Session.GetString("UserEmail") ?? "admin", Action = action,
                MainModel = cur?.MainModel, FallbackModel = cur?.FallbackModel, SecondaryFallbackModel = cur?.SecondaryFallbackModel,
                BlockedModels = cur?.BlockedModels, ThinkingLevel = cur?.ThinkingLevel, TimeoutSeconds = cur?.TimeoutSeconds
            });
        }

        private async Task<IActionResult> WriteAiAsync(AiModelConfigService ai, AiModelSetting? values, string action)
        {
            await SnapshotAiAsync(action);
            var row = await _db.AiModelSettings.FirstOrDefaultAsync(x => x.Id == 1);
            if (values == null) { if (row != null) _db.AiModelSettings.Remove(row); }
            else
            {
                if (row == null) { row = new AiModelSetting { Id = 1 }; _db.AiModelSettings.Add(row); }
                row.MainModel = values.MainModel; row.FallbackModel = values.FallbackModel; row.SecondaryFallbackModel = values.SecondaryFallbackModel;
                row.BlockedModels = values.BlockedModels; row.ThinkingLevel = values.ThinkingLevel; row.TimeoutSeconds = values.TimeoutSeconds;
                row.UpdatedAt = DateTime.UtcNow; row.UpdatedBy = HttpContext.Session.GetString("UserEmail") ?? "admin";
            }
            await _db.SaveChangesAsync();
            ai.Apply(values == null ? null : row);
            _logger.LogInformation("Admin {Admin}: AI models {Action}.", HttpContext.Session.GetString("UserEmail"), action);
            TempData["SuccessMessage"] = "Setările AI au fost salvate și se aplică imediat (pe celelalte servere în max. 30 de secunde).";
            return RedirectToAction(nameof(AiModels));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SaveAiModels([FromServices] AiModelConfigService ai, string mainModel, string? fallbackModel,
            string? secondaryFallbackModel, string? blockedModels, string? thinkingLevel, int? timeoutSeconds)
        {
            string N(string? x) => (x ?? "").Trim();
            var blocked = AiModelConfigService.ParseBlocked(blockedModels);
            var cur = ai.Compute(await _db.AiModelSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1));
            var errors = new List<string>();
            if (N(mainModel) == "") errors.Add("Modelul principal este obligatoriu.");
            foreach (var (label, m) in new[] { ("principal", N(mainModel)), ("rezerva 1", N(fallbackModel)), ("rezerva 2", N(secondaryFallbackModel)) })
            {
                if (m == "") continue;
                if (blocked.Contains(m.ToLowerInvariant())) errors.Add($"Modelul {label} ({m}) este în lista de modele blocate.");
                var unchanged = string.Equals(m, cur.Main, StringComparison.OrdinalIgnoreCase) || string.Equals(m, cur.Fallback, StringComparison.OrdinalIgnoreCase)
                                || string.Equals(m, cur.Secondary, StringComparison.OrdinalIgnoreCase);
                if (!unchanged && !AiTestedRecently(m)) errors.Add($"Modelul {label} ({m}) trebuie testat cu succes înainte de salvare (butonul Testează).");
            }
            var lvl = N(thinkingLevel).ToLowerInvariant();
            if (lvl != "" && !AiModelConfigService.Levels.Contains(lvl)) errors.Add("Nivel de gândire invalid.");
            if (timeoutSeconds is not null and (< 60 or > 900)) errors.Add("Timpul maxim trebuie să fie între 60 și 900 de secunde.");
            if (errors.Count > 0)
            {
                TempData["ErrorMessage"] = string.Join(" ", errors);
                return RedirectToAction(nameof(AiModels));
            }
            return await WriteAiAsync(ai, new AiModelSetting
            {
                MainModel = N(mainModel), FallbackModel = N(fallbackModel), SecondaryFallbackModel = N(secondaryFallbackModel),
                BlockedModels = blocked.Length == 0 ? null : string.Join(",", blocked), ThinkingLevel = lvl == "" ? null : lvl, TimeoutSeconds = timeoutSeconds
            }, "save");
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public Task<IActionResult> ResetAiModels([FromServices] AiModelConfigService ai) => WriteAiAsync(ai, null, "reset");

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> RestoreAiModels([FromServices] AiModelConfigService ai, int id)
        {
            var h = await _db.AiModelSettingHistory.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id);
            if (h == null) return RedirectToAction(nameof(AiModels));
            if (h.MainModel == null && h.FallbackModel == null && h.SecondaryFallbackModel == null && h.BlockedModels == null
                && h.ThinkingLevel == null && h.TimeoutSeconds == null)
                return await WriteAiAsync(ai, null, "restore");
            return await WriteAiAsync(ai, new AiModelSetting
            {
                MainModel = h.MainModel, FallbackModel = h.FallbackModel, SecondaryFallbackModel = h.SecondaryFallbackModel,
                BlockedModels = h.BlockedModels, ThinkingLevel = h.ThinkingLevel, TimeoutSeconds = h.TimeoutSeconds
            }, "restore");
        }

        // Referral program overview: who invited whom, what they bought, bonus earned.
        [HttpGet]
        public async Task<IActionResult> Referrals([FromServices] ReferralService referrals)
        {
            ViewBag.TotalReferred = await _db.Users.CountAsync(u => u.ReferredByEmail != null);
            return View(await referrals.GetAllSummariesAsync());
        }

        [HttpGet]
        public async Task<IActionResult> CreditPackagesAdmin()
        {
            await _promotions.GetAllAsync(); // refreshes the effective package list
            return View("CreditPackages", CreditPackages.All);
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SaveCreditPackages(string[] keys, string[] prices, int[] credits, string[]? active)
        {
            var admin = HttpContext.Session.GetString("UserEmail") ?? "admin";
            if (keys.Length != prices.Length || keys.Length != credits.Length)
            {
                TempData["ErrorMessage"] = "Date incomplete. Nimic nu a fost salvat.";
                return RedirectToAction(nameof(CreditPackagesAdmin));
            }
            var on = new HashSet<string>(active ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);
            var items = new List<(string, decimal, int, bool)>();
            for (int i = 0; i < keys.Length; i++)
            {
                var raw = (prices[i] ?? "").Trim().Replace(',', '.');
                if (CreditPackages.Defaults.All(d => !d.Key.Equals(keys[i], StringComparison.OrdinalIgnoreCase))
                    || !decimal.TryParse(raw, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var price)
                    || price < 0.5m || price > 100000m || credits[i] < 1 || credits[i] > 100000)
                {
                    TempData["ErrorMessage"] = $"Valoare invalidă la pachetul „{keys[i]}” (preț minim 0,50 €, credite între 1 și 100000). Nimic nu a fost salvat.";
                    return RedirectToAction(nameof(CreditPackagesAdmin));
                }
                items.Add((keys[i], price, credits[i], on.Contains(keys[i])));
            }
            await _promotions.SavePackagesAsync(items, admin);
            _logger.LogInformation("Admin {Admin}: credit packages updated: {Items}", admin,
                string.Join("; ", items.Select(x => $"{x.Item1}={x.Item2}€/{x.Item3}cr/{(x.Item4 ? "on" : "off")}")));
            TempData["SuccessMessage"] = "Pachetele au fost salvate. Noile valori sunt active pe site.";
            return RedirectToAction(nameof(CreditPackagesAdmin));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResetCreditPackages()
        {
            await _promotions.ResetPackagesAsync();
            _logger.LogInformation("Admin {Admin}: credit packages reset to defaults", HttpContext.Session.GetString("UserEmail"));
            TempData["SuccessMessage"] = "Pachetele au revenit la valorile inițiale.";
            return RedirectToAction(nameof(CreditPackagesAdmin));
        }

        [HttpGet]
        public async Task<IActionResult> Promotions()
            => View(await _promotions.GetAllAsync());

        /// <summary>
        /// One toggle click. <paramref name="module"/> is "all" or a module key;
        /// <paramref name="level"/> is 20, 50 or 0 (0 = stop purchases).
        /// </summary>
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SetPromotion(string module, int level, bool enabled)
        {
            var admin = HttpContext.Session.GetString("UserEmail") ?? "admin";
            var targets = string.Equals(module, "all", StringComparison.OrdinalIgnoreCase)
                ? PromotionService.Modules
                : new[] { AccountTypes.Normalize(module) };
            try
            {
                foreach (var m in targets)
                {
                    if (level == 0) await _promotions.SetSuspendedAsync(m, enabled, admin);
                    else await _promotions.SetDiscountAsync(m, level, enabled, admin);
                }
                TempData["SuccessMessage"] = Loc.T("AdminPromoSaved");
                _logger.LogInformation("Admin {Admin}: promotion level {Level} → {Enabled} for {Modules}",
                    admin, level, enabled, string.Join(",", targets));
            }
            catch (ArgumentOutOfRangeException)
            {
                TempData["ErrorMessage"] = "Invalid module or level.";
            }
            return RedirectToAction(nameof(Promotions));
        }

        // =====================================================================
        //  Promo codes
        // =====================================================================
        [HttpGet]
        public async Task<IActionResult> PromoCodes()
        {
            var list = await _db.PromoCodes
                .OrderByDescending(p => p.CreatedAt)
                .ToListAsync();
            return View(list);
        }

        [HttpGet]
        public IActionResult NewPromoCode()
            => View("PromoCodeForm", new PromoCodeViewModel
            {
                ValidFrom = DateTime.UtcNow,
                ValidUntil = DateTime.UtcNow.AddMonths(1)
            });

        [HttpGet]
        public async Task<IActionResult> EditPromoCode(int id)
        {
            var p = await _db.PromoCodes.FindAsync(id);
            if (p == null) return RedirectToAction(nameof(PromoCodes));

            return View("PromoCodeForm", new PromoCodeViewModel
            {
                Id = p.Id,
                Code = p.Code,
                CreditsToAdd = p.CreditsToAdd,
                ValidFrom = p.ValidFrom,
                ValidUntil = p.ValidUntil,
                MaxUses = p.MaxUses,
                IsActive = p.IsActive
            });
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> SavePromoCode(PromoCodeViewModel model)
        {
            if (!ModelState.IsValid) return View("PromoCodeForm", model);

            if (model.ValidUntil <= model.ValidFrom)
            {
                ModelState.AddModelError(nameof(model.ValidUntil), "End date must be after start date.");
                return View("PromoCodeForm", model);
            }

            var codeNorm = model.Code.Trim();

            if (model.Id == 0)
            {
                // create
                var exists = await _db.PromoCodes.AnyAsync(p => p.Code == codeNorm);
                if (exists)
                {
                    ModelState.AddModelError(nameof(model.Code), "A promo code with this name already exists.");
                    return View("PromoCodeForm", model);
                }
                _db.PromoCodes.Add(new PromoCode
                {
                    Code = codeNorm,
                    CreditsToAdd = model.CreditsToAdd,
                    ValidFrom = model.ValidFrom,
                    ValidUntil = model.ValidUntil,
                    MaxUses = model.MaxUses,
                    IsActive = model.IsActive,
                    CreatedAt = DateTime.UtcNow
                });
                TempData["SuccessMessage"] = $"Promo code {codeNorm} created.";
            }
            else
            {
                var p = await _db.PromoCodes.FindAsync(model.Id);
                if (p == null) return RedirectToAction(nameof(PromoCodes));

                p.Code = codeNorm;
                p.CreditsToAdd = model.CreditsToAdd;
                p.ValidFrom = model.ValidFrom;
                p.ValidUntil = model.ValidUntil;
                p.MaxUses = model.MaxUses;
                p.IsActive = model.IsActive;
                TempData["SuccessMessage"] = $"Promo code {codeNorm} updated.";
            }

            await _db.SaveChangesAsync();
            return RedirectToAction(nameof(PromoCodes));
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeletePromoCode(int id)
        {
            var p = await _db.PromoCodes.FindAsync(id);
            if (p == null) return RedirectToAction(nameof(PromoCodes));

            _db.PromoCodes.Remove(p);
            await _db.SaveChangesAsync();
            TempData["SuccessMessage"] = $"Promo code {p.Code} deleted.";
            return RedirectToAction(nameof(PromoCodes));
        }
    }
}
