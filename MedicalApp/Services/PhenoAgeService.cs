using System.Net.Http.Json;
using System.Text.Json;
using MedicalApp.Models;
using Microsoft.Extensions.Options;

namespace MedicalApp.Services
{
    // Adds the PhenoAge block to a finished interpretation. Never throws:
    // the interpretation must go on even if this step fails.
    public class PhenoAgeService
    {
        private readonly IHttpClientFactory _http;
        private readonly GeminiSettings _settings;
        private readonly ILogger<PhenoAgeService> _logger;

        public PhenoAgeService(IHttpClientFactory http, IOptions<GeminiSettings> settings, ILogger<PhenoAgeService> logger)
        {
            _http = http; _settings = settings.Value; _logger = logger;
        }

        public async Task<bool> EnrichAsync(InterpretationResult result, int? profileBirthYear, string languageCode, CancellationToken ct)
        {
            try
            {
                var bio = PhenoAgeCalculator.Evaluate(result, profileBirthYear);
                result.BiologicalAge = bio;
                if (bio?.PhenoAge != null)
                    bio.Comment = await CommentAsync(bio, languageCode, ct);
                return bio != null;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PhenoAge step failed. Continuing without the biological age.");
                result.BiologicalAge = null;
                return false;
            }
        }

        private async Task<string?> CommentAsync(BiologicalAgeResult bio, string lang, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(_settings.ApiKey)) return null;
            try
            {
                var markers = string.Join("\n", bio.Markers.Select(m =>
                    $"- {m.Parameter ?? m.Key}: {m.Value} {m.Unit} (impact {m.ImpactYears:+0.0;-0.0} years, {m.ImpactPct}%)"));
                var prompt =
                    $"Write 3-4 short sentences for a patient, in the language with ISO code '{lang}', plain text, no lists, no markdown.\n" +
                    $"Topic: their biological age computed with PhenoAge (Levine 2018).\n" +
                    $"Chronological age: {bio.ChronologicalAge} years. Biological age: {(bio.IsUpperBound ? "at most " : "")}{bio.PhenoAge} years (difference {bio.DeltaYears:+0.0;-0.0} years).\n" +
                    $"Markers (impact = years added (+) or removed (-) versus typical healthy values):\n{markers}\n" +
                    "Explain what the difference means, name the 2 markers with the largest impact, and suggest what to discuss with the doctor. " +
                    "Do not diagnose, do not recompute the numbers, do not invent values. It is a statistical indicator, not a diagnosis.";
                var body = new
                {
                    contents = new[] { new { role = "user", parts = new[] { new { text = prompt } } } },
                    generationConfig = _settings.Model.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase)
                        ? (object)new { maxOutputTokens = 1024, thinkingConfig = new { thinkingLevel = "minimal" } }
                        : new { temperature = 0.3, maxOutputTokens = 1024, thinkingConfig = new { thinkingBudget = 0 } }
                };
                var url = $"{_settings.BaseUrl.TrimEnd('/')}/models/{_settings.Model}:generateContent?key={_settings.ApiKey}";
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(TimeSpan.FromSeconds(40));
                using var resp = await _http.CreateClient().PostAsJsonAsync(url, body, cts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("PhenoAge comment: Gemini returned {Status}", (int)resp.StatusCode);
                    return null;
                }
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token));
                var parts = doc.RootElement.GetProperty("candidates")[0].GetProperty("content").GetProperty("parts");
                var text = string.Concat(parts.EnumerateArray()
                    .Where(p => p.TryGetProperty("text", out _) && !(p.TryGetProperty("thought", out var t) && t.GetBoolean()))
                    .Select(p => p.GetProperty("text").GetString()));
                return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "PhenoAge comment failed. Showing the fixed text instead.");
                return null;
            }
        }
    }
}
