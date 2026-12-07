using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using MedicalApp.Data;
using MedicalApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace MedicalApp.Services
{
    /// <summary>Records when Google answers with a different model than the one requested (silent redirect).</summary>
    public static class AiModelWatch
    {
        public sealed record Mismatch(string Requested, string Served, DateTime At);
        private static readonly ConcurrentDictionary<string, Mismatch> _last = new(StringComparer.OrdinalIgnoreCase);

        public static void Report(string requested, string? served)
        {
            if (string.IsNullOrWhiteSpace(served)) return;
            var s = served.Trim();
            if (s.StartsWith("models/", StringComparison.OrdinalIgnoreCase)) s = s[7..];
            if (s.StartsWith(requested, StringComparison.OrdinalIgnoreCase) || requested.StartsWith(s, StringComparison.OrdinalIgnoreCase)) return;
            _last[requested] = new Mismatch(requested, s, DateTime.UtcNow);
        }

        public static IReadOnlyCollection<Mismatch> Recent(TimeSpan window) =>
            _last.Values.Where(m => DateTime.UtcNow - m.At < window).ToList();
    }

    public sealed record AiEffective(string Main, string? Fallback, string? Secondary, string[] Blocked, string? ThinkingLevel, int TimeoutSeconds);

    public sealed record AiTestResult(bool Ok, string Model, string? ServedModel, int Correct, int Total, long Ms,
        int InTokens, int OutTokens, decimal CostUsd, string? Error);

    /// <summary>
    /// Applies Admin → "Modele AI" overrides onto the shared GeminiSettings instance, so every service
    /// (which reads _settings.Model etc. at call time) picks them up without a redeploy.
    /// </summary>
    public class AiModelConfigService
    {
        public static readonly string[] Levels = { "minimal", "low", "medium", "high" };

        // Pro models reject "minimal"; "low" is the lowest level they accept.
        public static string? SafeLevel(string model, string? level) =>
            level == "minimal" && model.Contains("pro", StringComparison.OrdinalIgnoreCase) ? "low" : level;

        public async Task<List<string>> ListGoogleModelsAsync(CancellationToken ct = default)
        {
            var url = $"{_live.BaseUrl.TrimEnd('/')}/models?pageSize=1000&key={_live.ApiKey}";
            var http = _http.CreateClient();
            http.Timeout = TimeSpan.FromSeconds(30);
            using var doc = JsonDocument.Parse(await http.GetStringAsync(url, ct));
            return doc.RootElement.GetProperty("models").EnumerateArray()
                .Where(m => m.TryGetProperty("supportedGenerationMethods", out var g) && g.EnumerateArray().Any(x => x.GetString() == "generateContent"))
                .Select(m => (m.GetProperty("name").GetString() ?? "").Replace("models/", ""))
                .Where(n => n.StartsWith("gemini", StringComparison.OrdinalIgnoreCase) && !n.Contains("tts") && !n.Contains("image") && !n.Contains("embedding"))
                .OrderByDescending(n => n).ToList();
        }

        private readonly GeminiSettings _live;
        private readonly GeminiSettings _defaults;
        private readonly GeminiPricing _pricing;
        private readonly IHttpClientFactory _http;
        private readonly ILogger<AiModelConfigService> _logger;
        public DateTime? AppliedStamp { get; private set; }

        public AiModelConfigService(IOptions<GeminiSettings> live, IConfiguration cfg, IOptions<GeminiPricing> pricing,
            IHttpClientFactory http, ILogger<AiModelConfigService> logger)
        {
            _live = live.Value;
            _defaults = cfg.GetSection("Gemini").Get<GeminiSettings>() ?? new GeminiSettings();
            _pricing = pricing.Value;
            _http = http;
            _logger = logger;
        }

        public GeminiSettings Defaults => _defaults;

        public static string[] ParseBlocked(string? csv) =>
            (csv ?? "").Split(new[] { ',', ';', '\n', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(x => x.ToLowerInvariant()).Distinct().ToArray();

        public AiEffective Compute(AiModelSetting? row)
        {
            var blocked = ParseBlocked(row?.BlockedModels);
            bool ok(string? m) => !string.IsNullOrWhiteSpace(m) && !blocked.Contains(m.Trim().ToLowerInvariant());
            var main = ok(row?.MainModel) ? row!.MainModel!.Trim() : _defaults.Model;
            string? fb = row?.FallbackModel == null ? _defaults.FallbackModel : row.FallbackModel.Trim();
            string? fb2 = row?.SecondaryFallbackModel == null ? _defaults.SecondaryFallbackModel : row.SecondaryFallbackModel.Trim();
            var level = row?.ThinkingLevel != null && Levels.Contains(row.ThinkingLevel) ? row.ThinkingLevel : null;
            return new AiEffective(main, ok(fb) ? fb : null, ok(fb2) ? fb2 : null, blocked, level,
                row?.TimeoutSeconds is >= 60 and <= 900 ? row.TimeoutSeconds.Value : _defaults.TimeoutSeconds);
        }

        private static int BudgetFor(string level) => level switch { "minimal" => 0, "low" => 1024, "medium" => 4096, _ => 16384 };

        public void Apply(AiModelSetting? row)
        {
            var e = Compute(row);
            _live.Model = e.Main;
            _live.FallbackModel = e.Fallback;
            _live.SecondaryFallbackModel = e.Secondary;
            _live.ThinkingBudget = e.ThinkingLevel == null ? _defaults.ThinkingBudget : BudgetFor(e.ThinkingLevel);
            _live.TimeoutSeconds = e.TimeoutSeconds;
            AppliedStamp = row?.UpdatedAt ?? DateTime.MinValue;
            _logger.LogInformation("AI models applied: main={Main} fb={Fb} fb2={Fb2} thinking={Lvl} timeout={T}s blocked=[{B}]",
                e.Main, e.Fallback, e.Secondary, e.ThinkingLevel ?? "implicit", e.TimeoutSeconds, string.Join(",", e.Blocked));
        }

        public async Task ReloadAsync(AppDbContext db, CancellationToken ct = default)
        {
            var row = await db.AiModelSettings.AsNoTracking().FirstOrDefaultAsync(x => x.Id == 1, ct);
            if ((row?.UpdatedAt ?? DateTime.MinValue) != AppliedStamp) Apply(row);
        }

        // ---- "Testează": synthetic, anonymous bulletin with known values ----
        private static readonly (string Name, decimal Value)[] Expected =
        {
            ("Hemoglobina", 13.5m), ("Glicemie", 112m), ("Colesterol total", 245m), ("Creatinina", 0.9m), ("TSH", 2.1m)
        };

        private const string TestBulletin =
            "BULETIN DE ANALIZE (TEST ANONIM)\nHemoglobina 13,5 g/dL (12,0 - 16,0)\nGlicemie 112 mg/dL (70 - 100)\n" +
            "Colesterol total 245 mg/dL (< 200)\nCreatinina 0,90 mg/dL (0,60 - 1,10)\nTSH 2,10 µUI/mL (0,40 - 4,00)";

        public async Task<AiTestResult> TestAsync(string model, string? thinkingLevel = null, CancellationToken ct = default)
        {
            model = model.Trim();
            var sw = Stopwatch.StartNew();
            try
            {
                var isG3 = model.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase);
                var level = SafeLevel(model, Levels.Contains(thinkingLevel) ? thinkingLevel : null);
                object gen = !isG3
                    ? new { responseMimeType = "application/json", maxOutputTokens = 4096, temperature = 0.0 }
                    : level != null
                        ? new { responseMimeType = "application/json", maxOutputTokens = 4096, thinkingConfig = new { thinkingLevel = level } }
                        : (object)new { responseMimeType = "application/json", maxOutputTokens = 4096 };
                var body = new
                {
                    contents = new[] { new { role = "user", parts = new[] { new { text =
                        "Extract every lab value from the bulletin below. Answer ONLY with a JSON array of objects " +
                        "{\"name\": string, \"value\": number, \"unit\": string, \"status\": \"normal\"|\"high\"|\"low\"}. " +
                        "Use a dot as decimal separator.\n\n" + TestBulletin } } } },
                    generationConfig = gen
                };
                var url = $"{_live.BaseUrl.TrimEnd('/')}/models/{Uri.EscapeDataString(model)}:generateContent?key={_live.ApiKey}";
                var http = _http.CreateClient();
                http.Timeout = TimeSpan.FromSeconds(90);
                using var resp = await http.PostAsync(url, new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"), ct);
                var txt = await resp.Content.ReadAsStringAsync(ct);
                sw.Stop();
                if (!resp.IsSuccessStatusCode)
                {
                    string msg = $"HTTP {(int)resp.StatusCode}";
                    try { msg += ": " + JsonDocument.Parse(txt).RootElement.GetProperty("error").GetProperty("message").GetString(); } catch { }
                    return new AiTestResult(false, model, null, 0, Expected.Length, sw.ElapsedMilliseconds, 0, 0, 0, msg.Length > 300 ? msg[..300] : msg);
                }
                using var doc = JsonDocument.Parse(txt);
                var root = doc.RootElement;
                string? served = root.TryGetProperty("modelVersion", out var mv) ? mv.GetString() : null;
                int inT = 0, outT = 0;
                if (root.TryGetProperty("usageMetadata", out var u))
                {
                    if (u.TryGetProperty("promptTokenCount", out var a)) inT = a.GetInt32();
                    if (u.TryGetProperty("candidatesTokenCount", out var b)) outT = b.GetInt32();
                    if (u.TryGetProperty("thoughtsTokenCount", out var c)) outT += c.GetInt32();
                }
                var answer = root.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts")[0].GetProperty("text").GetString() ?? "[]";
                int s = answer.IndexOf('['), e2 = answer.LastIndexOf(']');
                using var arr = JsonDocument.Parse(s >= 0 && e2 > s ? answer[s..(e2 + 1)] : "[]");
                int correct = 0;
                foreach (var (name, value) in Expected)
                {
                    var hit = arr.RootElement.EnumerateArray().Any(x =>
                        x.TryGetProperty("name", out var n) && (n.GetString() ?? "").Contains(name.Split(' ')[0], StringComparison.OrdinalIgnoreCase) &&
                        x.TryGetProperty("value", out var v) && Num(v) is decimal d && Math.Abs(d - value) < 0.001m);
                    if (hit) correct++;
                }
                var cost = _pricing.Resolve(model).ComputeCost(inT, outT);
                return new AiTestResult(correct >= Expected.Length - 1, model, served, correct, Expected.Length, sw.ElapsedMilliseconds, inT, outT, cost,
                    correct >= Expected.Length - 1 ? null : "Valorile citite nu corespund buletinului de test.");
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "AI model test failed for {Model}.", model);
                return new AiTestResult(false, model, null, 0, Expected.Length, sw.ElapsedMilliseconds, 0, 0, 0, ex.Message.Length > 300 ? ex.Message[..300] : ex.Message);
            }
        }

        private static decimal? Num(JsonElement v) =>
            v.ValueKind == JsonValueKind.Number ? v.GetDecimal()
            : v.ValueKind == JsonValueKind.String && decimal.TryParse((v.GetString() ?? "").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var d) ? d : null;
    }

    /// <summary>Keeps every server in sync with the Admin AI settings (30 s) and sends AI health alerts (15 min).</summary>
    public class AiModelSyncService : BackgroundService
    {
        private readonly IServiceProvider _sp;
        private readonly AiModelConfigService _cfg;
        private readonly ILogger<AiModelSyncService> _logger;
        private readonly Dictionary<string, DateTime> _alerted = new();
        private DateTime _lastAlertCheck = DateTime.MinValue;

        public AiModelSyncService(IServiceProvider sp, AiModelConfigService cfg, ILogger<AiModelSyncService> logger)
        { _sp = sp; _cfg = cfg; _logger = logger; }

        protected override async Task ExecuteAsync(CancellationToken stop)
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var scope = _sp.CreateScope();
                    var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                    await _cfg.ReloadAsync(db, stop);
                    if (DateTime.UtcNow - _lastAlertCheck > TimeSpan.FromMinutes(15))
                    {
                        _lastAlertCheck = DateTime.UtcNow;
                        await CheckAlertsAsync(scope.ServiceProvider, db, stop);
                    }
                }
                catch (Exception ex) when (!stop.IsCancellationRequested)
                {
                    _logger.LogDebug(ex, "AI settings sync skipped (migration not applied yet?).");
                }
                try { await Task.Delay(TimeSpan.FromSeconds(30), stop); } catch (TaskCanceledException) { }
            }
        }

        private async Task CheckAlertsAsync(IServiceProvider sp, AppDbContext db, CancellationToken ct)
        {
            var since = DateTime.UtcNow.AddHours(-1);
            var rows = await db.AiUsageLogs.AsNoTracking().Where(l => l.CreatedAt >= since)
                .GroupBy(l => l.ModelUsed)
                .Select(g => new { Model = g.Key, Total = g.Count(), Errors = g.Count(x => x.Status != "success") })
                .ToListAsync(ct);
            var lines = new List<string>();
            foreach (var r in rows.Where(r => r.Total >= 5 && r.Errors * 100 / r.Total > 20))
                if (Due("err:" + r.Model)) lines.Add($"Modelul <b>{r.Model}</b>: {r.Errors} erori din {r.Total} apeluri în ultima oră ({r.Errors * 100 / r.Total}%).");
            foreach (var m in AiModelWatch.Recent(TimeSpan.FromHours(1)))
                if (Due("redir:" + m.Requested)) lines.Add($"Google a răspuns cu modelul <b>{m.Served}</b> deși aplicația a cerut <b>{m.Requested}</b> (redirecționare automată).");
            if (lines.Count == 0) return;

            var admins = sp.GetRequiredService<IOptions<AdminSettings>>().Value.Emails;
            var mail = sp.GetRequiredService<IEmailService>();
            var html = "<div style='font-family:Arial,sans-serif'><h3 style='color:#C25436'>&#9888; Alertă MyMedicalApp — modele AI</h3><p>" +
                       string.Join("</p><p>", lines) + "</p><p>Verifică <b>Admin → Modele AI</b>.</p></div>";
            foreach (var to in admins)
            {
                try { await mail.SendEmailAsync(to, "Alertă MyMedicalApp: problemă la modelele AI", html); }
                catch (Exception ex) { _logger.LogWarning(ex, "AI alert e-mail to {To} failed.", to); }
            }
        }

        private bool Due(string key)
        {
            if (_alerted.TryGetValue(key, out var at) && DateTime.UtcNow - at < TimeSpan.FromHours(6)) return false;
            _alerted[key] = DateTime.UtcNow;
            return true;
        }
    }
}
