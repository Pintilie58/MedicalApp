using MedicalApp.Models;
using Microsoft.Extensions.Options;
using System.Text;
using System.Text.Json;

namespace MedicalApp.Services
{
    /// <summary>
    /// Interpretation provider backed by Google Gemini 2.5 Flash via the public REST API.
    /// Gemini natively accepts PDFs (no text extraction needed) which dramatically
    /// improves accuracy on complex lab reports (multi-column tables, age-dependent
    /// reference ranges, dual-unit rows, scanned PDFs, etc.).
    ///
    /// Endpoint:
    ///   POST https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent?key={apiKey}
    ///
    /// Cost reference (gemini-2.5-flash, Feb 2026, paid tier):
    ///   ~$0.30 / 1M input tokens, ~$2.50 / 1M output tokens
    ///   (free tier covers typical MedicalApp volumes).
    /// </summary>
    public partial class GeminiMedicalInterpretationService : IMedicalInterpretationProvider
    {
        private readonly GeminiSettings _settings;
        private readonly IHttpClientFactory _httpClientFactory;
        private readonly GeminiRateLimiter _rateLimiter;
        private readonly ILogger<GeminiMedicalInterpretationService> _logger;

        /// <summary>
        /// Thought tokens reported by the last completed call. Surfaced so the
        /// controller can persist it next to the stage timings and the Admin
        /// panel can show whether "thinking" is where the seconds go.
        /// </summary>
        public int LastThoughtsTokenCount { get; private set; }

        private const string EndpointFormat =
            "{2}/models/{0}:generateContent?key={1}";

        // NOTE: LanguageNames used to be a private hardcoded dict here — it
        // is now sourced from SupportedLanguagesConfig.GetLangName() so
        // adding a new language never requires touching this file.
        // (Phase 3 cleanup, Feb 2026.)

        public GeminiMedicalInterpretationService(
            IOptions<GeminiSettings> options,
            IHttpClientFactory httpClientFactory,
            GeminiRateLimiter rateLimiter,
            ILogger<GeminiMedicalInterpretationService> logger)
        {
            _settings = options.Value;
            _httpClientFactory = httpClientFactory;
            _rateLimiter = rateLimiter;
            _logger = logger;
        }

        public async Task<(InterpretationResult Result, int InputTokens, int OutputTokens, string RawResponse)> InterpretPdfAsync(
            Stream pdfStream, string fileName, string languageCode,
            PatientContext? patientContext = null, CancellationToken ct = default,
            string? modelOverride = null)
        {
            if (string.IsNullOrWhiteSpace(_settings.ApiKey))
                throw new InvalidOperationException(
                    "Gemini API key is not configured. Run: dotnet user-secrets set \"Gemini:ApiKey\" \"<your-key>\"");

            // 1) Read the PDF into memory and Base64-encode it for inline_data
            byte[] pdfBytes;
            using (var ms = new MemoryStream())
            {
                await pdfStream.CopyToAsync(ms, ct);
                pdfBytes = ms.ToArray();
            }
            var pdfBase64 = Convert.ToBase64String(pdfBytes);

            return await CallGeminiAsync(
                languageCode: languageCode,
                fileName: fileName,
                patientContext: patientContext,
                pdfBase64: pdfBase64,
                pdfBytesLength: pdfBytes.Length,
                extractedText: null,
                ct: ct,
                modelOverride: modelOverride);
        }

        /// <summary>
        /// TEXT-BASED interpretation path.
        /// The PDF text is extracted upstream by <see cref="PdfTextExtractor"/> (PdfPig reads
        /// the PDF's text layer directly, so digits are LITERAL — no OCR hallucination
        /// possible like with the vision pipeline). Gemini then receives only the extracted
        /// text and focuses on medical reasoning, not on reading pixels. This dramatically
        /// reduces hallucinations on values, reference ranges and unit signs for digital PDFs.
        /// </summary>
        public Task<(InterpretationResult Result, int InputTokens, int OutputTokens, string RawResponse)> InterpretAsync(
            string extractedText, string languageCode, CancellationToken ct = default)
            => InterpretTextAsync(extractedText, fileName: "(text extracted from PDF)",
                                  languageCode: languageCode, patientContext: null, ct: ct);

        /// <summary>Internal text-based interpretation with optional patient context.</summary>
        public async Task<(InterpretationResult Result, int InputTokens, int OutputTokens, string RawResponse)> InterpretTextAsync(
            string extractedText, string fileName, string languageCode,
            PatientContext? patientContext = null, CancellationToken ct = default,
            string? modelOverride = null)
        {
            if (string.IsNullOrWhiteSpace(_settings.ApiKey))
                throw new InvalidOperationException(
                    "Gemini API key is not configured. Run: dotnet user-secrets set \"Gemini:ApiKey\" \"<your-key>\"");

            if (string.IsNullOrWhiteSpace(extractedText) || extractedText.Length < 50)
                throw new InvalidOperationException(
                    "Extracted text is empty or too short for text-based Gemini interpretation.");

            return await CallGeminiAsync(
                languageCode: languageCode,
                fileName: fileName,
                patientContext: patientContext,
                pdfBase64: null,
                pdfBytesLength: 0,
                extractedText: extractedText,
                ct: ct,
                modelOverride: modelOverride);
        }

        /// <summary>
        /// Shared core that builds the Gemini request and parses the response. Either a
        /// base64 PDF (vision path) OR an extracted-text string (text path) is provided,
        /// never both. The same prompt and JSON schema are used in either case; only the
        /// input modality and a couple of lines in the user prompt differ.
        /// </summary>
        private async Task<(InterpretationResult Result, int InputTokens, int OutputTokens, string RawResponse)> CallGeminiAsync(
            string languageCode, string fileName, PatientContext? patientContext,
            string? pdfBase64, int pdfBytesLength,
            string? extractedText, CancellationToken ct,
            string? modelOverride = null,
            string? userPromptAddendum = null,
            string? thinkingLevelOverride = null,
            bool allowSplitPipeline = true)
        {
            // Source of truth: SupportedLanguagesConfig.
            var languageName = SupportedLanguagesConfig.GetLangName(languageCode);

            // SPLIT PIPELINE (opt-in via Gemini:PipelineMode). Only on the happy
            // path: once the controller has escalated to a fallback model we stay
            // on the proven monolithic call.
            if (allowSplitPipeline
                && modelOverride == null
                && string.Equals(_settings.PipelineMode, "split", StringComparison.OrdinalIgnoreCase))
            {
                try
                {
                    return await RunSplitPipelineAsync(
                        languageCode, languageName, fileName, patientContext,
                        pdfBase64, pdfBytesLength, extractedText, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw; // the user navigated away — do not burn a second pipeline
                }
                catch (Exception splitEx)
                {
                    // Do not leave half-filled split telemetry on the row — the
                    // report about to be produced comes from the monolithic call.
                    LastStageTimings.Clear();

                    // ...but DO leave a visible trace of WHY, otherwise a fallback
                    // looks like "it just ran monolithic" in the Admin panel.
                    var reason = splitEx is GeminiTransientException gte
                        ? $"HTTP {gte.HttpStatusCode}"
                        : splitEx.GetType().Name.Replace("Exception", "");
                    var label = $"mono <- split fail: {reason}";
                    LastModelsUsed = label.Length <= 40 ? label : label[..40];

                    _logger.LogWarning(splitEx,
                        "Split pipeline failed ({Reason}) — falling back to the monolithic Gemini call.", reason);
                }
            }

            // Pick the model to call: explicit override (controller's fallback path)
            // wins over the configured default. This is the ONLY behavioural difference
            // between a normal call and a fallback call — the prompt, schema, language
            // and patient context are all identical.
            var modelName = !string.IsNullOrWhiteSpace(modelOverride)
                ? modelOverride!
                : _settings.Model;

            // 2) Build the prompts.
            // We replace the `{LANGUAGE_NAME}` placeholder in the system prompt with the
            // actual target language name (e.g. "Romanian"). Flash usually figures out
            // the placeholder from context, but Gemini 2.5 Pro and Gemini 3 are more
            // pedantic — they sometimes treat literal `{LANGUAGE_NAME}` as an opaque
            // token and ignore the localization directive. Interpolating the real
            // language name removes that ambiguity for all models.
            var systemPrompt = BuildSystemPrompt().Replace("{LANGUAGE_NAME}", languageName);
            var userPrompt = BuildUserPrompt(languageName, languageCode, fileName, patientContext,
                                             hasInlinePdf: pdfBase64 != null,
                                             extractedText: extractedText);

            // Stage-specific output contract (split pipeline). Empty on the
            // monolithic path, so the prompt is byte-for-byte the historical one.
            if (!string.IsNullOrWhiteSpace(userPromptAddendum))
                userPrompt += "\n\n" + userPromptAddendum;

            // 3) Send the request. PostAsync is the shared low-level call (HTTP,
            // error taxonomy, wrapper parsing, token accounting) reused by the
            // split pipeline's stages.
            var raw = await PostAsync(
                systemPrompt: systemPrompt,
                userPrompt: userPrompt,
                pdfBase64: pdfBase64,
                modelName: modelName,
                thinkingBudget: _settings.ThinkingBudget,
                thinkingLevel: thinkingLevelOverride,
                logContext: pdfBase64 != null
                    ? $"VISION mode, PDF bytes {pdfBytesLength}"
                    : $"TEXT mode, {extractedText?.Length ?? 0} chars",
                languageCode: languageCode,
                ct: ct);

            var modelText = raw.Text;
            var finishReason = raw.FinishReason;
            int inputTokens = raw.InputTokens;
            int outputTokens = raw.OutputTokens;


            // 5) Strip any accidental markdown fences and extract JSON, then parse
            var cleaned = ExtractJsonObject(modelText);

            var jsonOptions = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true,
                AllowTrailingCommas = true,
                ReadCommentHandling = JsonCommentHandling.Skip
            };

            InterpretationResult? result;
            try
            {
                result = JsonSerializer.Deserialize<InterpretationResult>(cleaned, jsonOptions);
            }
            catch (JsonException firstEx)
            {
                // Plan A: defensive JSON auto-repair.
                // On very long Gemini outputs (~6k+ tokens) the model occasionally
                // emits malformed JSON. We have two complementary repairs:
                //   1. RAW NEWLINE INSIDE STRING — Gemini sometimes emits a
                //      literal '\n' (0x0A) byte instead of '\\n' inside the
                //      "recommendations", "explanation" or "summary" string
                //      values. This is the JsonReaderException "0x0A is invalid
                //      within a JSON string". TryRepairRawNewlinesInStrings()
                //      escapes them in-place.
                //   2. STRUCTURAL DRIFT — the model occasionally drops a closing
                //      brace between two adjacent objects in an array. Signature:
                //      `... "value" , { ... }` instead of `... "value" }, { ... }`.
                //      TryRepairGeminiJsonDrift() inserts the missing brace.
                // We run them sequentially; the more "easy" one (newlines) goes
                // first because it tends to mask the structural one. Either is
                // far cheaper than the controller's full ~60s retry loop.
                var repaired = TryRepairRawNewlinesInStrings(cleaned, firstEx, _logger);
                if (repaired == null || ReferenceEquals(repaired, cleaned))
                {
                    repaired = TryRepairGeminiJsonDrift(cleaned, firstEx, _logger);
                }
                else
                {
                    // Newline-repair succeeded; the drift-repair may still help if
                    // the JSON had BOTH defects. Run drift-repair on top.
                    var draft = TryRepairGeminiJsonDrift(repaired, firstEx, _logger);
                    if (draft != null) repaired = draft;
                }
                if (repaired != null && !ReferenceEquals(repaired, cleaned))
                {
                    try
                    {
                        result = JsonSerializer.Deserialize<InterpretationResult>(repaired, jsonOptions);
                        _logger.LogWarning(
                            "Gemini JSON auto-repair succeeded. Original error: {Err}. The interpretation pipeline continued without a retry.",
                            firstEx.Message);
                        cleaned = repaired; // for downstream consumers (re-serialize, debug)
                    }
                    catch (JsonException secondEx)
                    {
                        _logger.LogError(secondEx,
                            "Gemini JSON auto-repair FAILED on second parse. FinishReason={Finish}. Original error: {OrigErr}. Cleaned (first 3000 chars): {Body}",
                            finishReason, firstEx.Message, Truncate(cleaned, 3000));
                        throw new InvalidOperationException(
                            "The AI returned an unparseable response. Please try again.", secondEx);
                    }
                }
                else
                {
                    _logger.LogError(firstEx,
                        "Failed to parse Gemini structured JSON. FinishReason={Finish}. Cleaned (first 3000 chars): {Body}",
                        finishReason, Truncate(cleaned, 3000));
                    throw new InvalidOperationException(
                        "The AI returned an unparseable response. Please try again.", firstEx);
                }
            }

            if (result == null)
                throw new InvalidOperationException("The AI returned an empty response.");

            // Self-audit verification: the model declares an expected count of
            // parameters (via _extraction_audit). Historically we forced an
            // expensive retry whenever declared > emitted by ≥2. But on dense
            // reports (60+ parameters) Gemini Flash/Pro/3.1-Pro ALL consistently
            // miss 2-4 items due to internal dedup — retrying repeats the same
            // miss pattern and burns 5-10 minutes for no gain.
            //
            // Feb 2026 tolerance policy:
            //   * ≥ 95% completeness         → WARN + accept (small loss on dense
            //                                   report; verified on CIRIP 75/78)
            //   * off-by-one on ≥5 params    → WARN + accept (legacy case)
            //   * anything worse             → force retry (existing behaviour)
            //
            // The independent post-Gemini audit below still runs and can flag
            // genuine hallucinations against the PDF text layer.
            if (result.IsMedicalAnalysis && result.Audit != null)
            {
                var listed = result.KeyResults?.Count ?? 0;
                var expected = result.Audit.ExpectedCount;
                var auditNames = result.Audit.ParameterNames?.Count ?? 0;

                // Use the larger of expected_count and parameter_names.Count as
                // ground truth (the model sometimes fills only one of them).
                var groundTruth = Math.Max(expected, auditNames);

                if (groundTruth > listed)
                {
                    var missing = groundTruth - listed;
                    var completenessPct = listed * 100.0 / groundTruth;

                    bool tolerable = completenessPct >= 95.0
                                  || (missing == 1 && groundTruth >= 5);

                    if (tolerable)
                    {
                        _logger.LogWarning(
                            "Gemini self-audit tolerated: {Listed}/{GroundTruth} parameters " +
                            "({Pct:F1}% completeness, {Missing} missing). Accepting result.",
                            listed, groundTruth, completenessPct, missing);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "Gemini self-audit mismatch: declared {GroundTruth} parameters but emitted only {Listed} in key_results " +
                            "({Pct:F1}% completeness). Forcing retry.",
                            groundTruth, listed, completenessPct);
                        throw new InvalidOperationException(
                            $"Gemini extraction incomplete: {listed}/{groundTruth} parameters ({completenessPct:F1}% completeness). Retrying.");
                    }
                }
            }

            // ====================================================================
            // INDEPENDENT POST-GEMINI COMPLETENESS AUDIT
            // ====================================================================
            // Different from the self-audit above: that one compares Gemini's
            // OWN counts (expected_count vs key_results.Count). It can't catch
            // the case where Gemini visually missed a row entirely — both
            // counts then agree on the same wrong number.
            //
            // This audit uses a TOTALLY INDEPENDENT source of truth: the PDF's
            // text layer extracted via PdfPig. A divergence between the two
            // sources is logged as WARNING and NEVER blocks the response or
            // modifies key_results. Pure observational layer for telemetry.
            //
            // Feature-flagged via Gemini:CompletenessAuditEnabled (default true,
            // because the auditor only LOGS — zero behavioural impact). Set
            // false in appsettings.json if you ever want to silence it.
            // ====================================================================
            if (_settings.CompletenessAuditEnabled && result.KeyResults != null)
            {
                try
                {
                    string? auditText = extractedText;
                    if (string.IsNullOrEmpty(auditText) && !string.IsNullOrEmpty(pdfBase64))
                    {
                        // CAM Vision path: re-extract text purely for the audit.
                        // PdfTextExtractor is local, deterministic and cheap
                        // (~50ms on a typical lab PDF).
                        var pdfBytes = Convert.FromBase64String(pdfBase64);
                        using var pdfMs = new MemoryStream(pdfBytes);
                        auditText = PdfTextExtractor.Extract(pdfMs);
                    }

                    InterpretationCompletenessAuditor.Audit(
                        auditText,
                        result.KeyResults.Count,
                        _logger);
                }
                catch (Exception auditEx)
                {
                    // The audit is observational. A failure here MUST NOT
                    // break the interpretation flow — we just log and move on.
                    _logger.LogWarning(auditEx,
                        "Completeness audit failed silently (non-fatal).");
                }
            }

            return (result, inputTokens, outputTokens, cleaned);
        }

        /// <summary>Not implemented for Gemini provider - use InterpretPdfAsync instead.</summary>
        // (Old vision-only stub removed - InterpretAsync is now implemented as the text-based path
        //  pointing to InterpretTextAsync, see above.)

        // =========================================================================
        // Request body construction
        // =========================================================================
        private string BuildRequestBody(string systemPrompt, string userPrompt, string? pdfBase64,
                                       string modelName, int thinkingBudget, string? thinkingLevel)
        {
            // We rely on responseMimeType=application/json (Gemini's "JSON mode") plus a
            // detailed schema described in the prompt. Gemini also supports responseSchema,
            // but mixing it with PDF inline_data is brittle - JSON mode + a strict prompt
            // is sufficient and more flexible.
            //
            // Build the user-message parts: always the prompt text; optionally the PDF
            // as inline_data (vision path).
            object[] userParts;
            if (pdfBase64 != null)
            {
                userParts = new object[]
                {
                    new { text = userPrompt },
                    new
                    {
                        inline_data = new
                        {
                            mime_type = "application/pdf",
                            data = pdfBase64
                        }
                    }
                };
            }
            else
            {
                // Text-only path: the extracted text is embedded inside userPrompt itself.
                userParts = new object[] { new { text = userPrompt } };
            }

            var payload = new
            {
                systemInstruction = new
                {
                    parts = new[] { new { text = systemPrompt } }
                },
                contents = new[]
                {
                    new
                    {
                        role = "user",
                        parts = userParts
                    }
                },
                generationConfig = BuildGenerationConfig(modelName, thinkingBudget, thinkingLevel)
            };

            return JsonSerializer.Serialize(payload);
        }

        /// <summary>
        /// generationConfig, including the thinking control that matches the model
        /// generation: Gemini 3.x wants <c>thinkingLevel</c> (minimal|low|medium|high),
        /// Gemini 2.5 wants a numeric <c>thinkingBudget</c>. Sending both confuses
        /// the 3.x models, so exactly one is emitted — or neither, which keeps
        /// Google's own dynamic thinking (the historical default).
        /// </summary>
        private object BuildGenerationConfig(string modelName, int thinkingBudget, string? thinkingLevel)
        {
            bool isGemini3 = modelName.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase);
            var level = AiModelConfigService.SafeLevel(modelName, ResolveThinkingLevel(modelName, thinkingBudget, thinkingLevel));

            // Gemini 3.x understands thinkingLevel...
            if (isGemini3 && level != null)
            {
                return new
                {
                    temperature = _settings.Temperature,
                    maxOutputTokens = _settings.MaxOutputTokens,
                    responseMimeType = "application/json",
                    thinkingConfig = new { thinkingLevel = level }
                };
            }

            // ...while Gemini 2.5 only understands a numeric budget, so a level
            // asked for by the split pipeline is translated instead of being sent
            // as an unknown field (which the 2.5 endpoint rejects).
            int budget = thinkingBudget;
            if (!isGemini3 && !string.IsNullOrWhiteSpace(thinkingLevel))
                budget = MapLevelToBudget(thinkingLevel!, modelName);
            // 2.5 Pro cannot disable thinking (budget 0 ⇒ HTTP 400); use its minimum instead.
            if (!isGemini3 && budget == 0 && modelName.Contains("pro", StringComparison.OrdinalIgnoreCase))
                budget = 128;

            if (budget >= 0)
            {
                return new
                {
                    temperature = _settings.Temperature,
                    maxOutputTokens = _settings.MaxOutputTokens,
                    responseMimeType = "application/json",
                    // Thought tokens are generated like any other output token, so
                    // they cost wall-clock time. 0 disables thinking (2.5 Flash),
                    // a small budget keeps some reasoning for the correlations.
                    thinkingConfig = new { thinkingBudget = budget }
                };
            }

            return new
            {
                temperature = _settings.Temperature,
                maxOutputTokens = _settings.MaxOutputTokens,
                responseMimeType = "application/json"
            };
        }

        /// <summary>
        /// minimal|low|medium|high -> a Gemini 2.5 thinkingBudget. Note that
        /// 2.5 Pro cannot disable thinking (minimum 128), so "minimal" becomes
        /// 128 there instead of 0.
        /// </summary>
        private static int MapLevelToBudget(string level, string modelName)
        {
            bool isPro = modelName.Contains("pro", StringComparison.OrdinalIgnoreCase);
            return level.Trim().ToLowerInvariant() switch
            {
                "minimal" => isPro ? 128 : 0,
                "low" => 1024,
                "medium" => 4096,
                "high" => 16384,
                _ => -1
            };
        }

        /// <summary>
        /// Explicit level wins. Otherwise, on Gemini 3.x only, a legacy numeric
        /// budget is translated to the equivalent level (Google's own mapping).
        /// Returns null when no level should be sent.
        /// </summary>
        private static string? ResolveThinkingLevel(string modelName, int thinkingBudget, string? thinkingLevel)
        {
            if (!string.IsNullOrWhiteSpace(thinkingLevel))
                return thinkingLevel!.Trim().ToLowerInvariant();

            bool isGemini3 = modelName.StartsWith("gemini-3", StringComparison.OrdinalIgnoreCase);
            if (!isGemini3 || thinkingBudget < 0) return null;

            return thinkingBudget switch
            {
                0 => "minimal",
                <= 2048 => "low",
                <= 8192 => "medium",
                _ => "high"
            };
        }

        // =========================================================================
        // Helpers
        // =========================================================================
        private static string Truncate(string s, int max)
            => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s[..max] + "...");

        private static string StripMarkdownFences(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return s;
            var t = s.Trim();
            if (t.StartsWith("```"))
            {
                // remove the opening fence (```json\n or ```\n)
                var firstNewline = t.IndexOf('\n');
                if (firstNewline > 0) t = t[(firstNewline + 1)..];
                if (t.EndsWith("```")) t = t[..^3];
            }
            return t.Trim();
        }

        /// <summary>
        /// Robustly extracts the first complete JSON object from the model output.
        /// Handles: markdown code fences, leading/trailing prose, BOM/whitespace.
        /// Returns the inner text unchanged if no balanced object is found (caller
        /// will then fail with a useful error message).
        /// </summary>
        private static string ExtractJsonObject(string s)
        {
            if (string.IsNullOrWhiteSpace(s)) return s ?? string.Empty;

            // Strip markdown code fences first
            var t = StripMarkdownFences(s);

            // Find the first '{' and the matching closing '}', ignoring braces inside strings
            int start = t.IndexOf('{');
            if (start < 0) return t;

            int depth = 0;
            bool inString = false;
            bool escape = false;

            for (int i = start; i < t.Length; i++)
            {
                char c = t[i];

                if (escape) { escape = false; continue; }
                if (c == '\\' && inString) { escape = true; continue; }
                if (c == '"') { inString = !inString; continue; }
                if (inString) continue;

                if (c == '{') depth++;
                else if (c == '}')
                {
                    depth--;
                    if (depth == 0)
                        return t.Substring(start, i - start + 1);
                }
            }

            // Unbalanced (likely truncated by MAX_TOKENS) - return what we have so the
            // JSON parser raises a clear error.
            return t.Substring(start);
        }

        // =========================================================================
        // JSON Auto-Repair — defensive last-mile fixer for Gemini structural drift
        // =========================================================================
        /// <summary>
        /// Attempts to repair the most common Gemini JSON malformations observed in
        /// production. Returns the repaired string when a fix was applied, OR the
        /// SAME reference as the input when no fix is applicable (caller compares
        /// references to decide whether to retry parsing).
        /// </summary>
        /// <remarks>
        /// Currently fixes:
        /// <list type="bullet">
        ///   <item><b>Missing-close-brace-between-array-objects</b>: pattern
        ///   <c>"\s*,\s*\n\s*\{</c> where the character before the comma is a closing
        ///   string quote (i.e. end of a property value). In an object array this
        ///   means a `}` was dropped just before the comma. Confirmed in
        ///   production on long outputs (~6.7k tokens) when patient has CV-risk
        ///   declared (longer prompt → longer output → higher drift risk).</item>
        /// </list>
        /// The repair is intentionally conservative: it ONLY inserts a `}` and only
        /// in positions whose surrounding context clearly identifies the drift. If
        /// the second parse also fails, the original error is propagated unchanged.
        /// </remarks>
        /// <summary>
        /// Escapes RAW newline / carriage-return / tab bytes that Gemini sometimes
        /// emits *inside* a JSON string value, which is illegal per RFC 8259.
        /// Symptom: <c>JsonReaderException "'0x0A' is invalid within a JSON string"</c>.
        /// Cause: on long structured outputs (recommendations, explanations) the
        /// model occasionally renders a paragraph break as a real '\n' byte
        /// instead of the escape sequence '\\n'. We walk the JSON once,
        /// track whether we are INSIDE a string literal, and inside strings
        /// replace 0x0A -> "\\n", 0x0D -> "\\r", 0x09 -> "\\t". Everything
        /// outside strings is copied verbatim, so the structural layout of
        /// the document is untouched.
        /// </summary>
        internal static string? TryRepairRawNewlinesInStrings(string json, JsonException originalError, ILogger? logger = null)
        {
            if (string.IsNullOrEmpty(json)) return json;

            // Quick path: if there is no candidate offender, skip the whole walk.
            // 0x0A / 0x0D are common in pretty-printed JSON OUTSIDE strings too,
            // so this is only a pre-filter to save allocations.
            if (json.IndexOf('\n') < 0 && json.IndexOf('\r') < 0 && json.IndexOf('\t') < 0)
                return json;

            var sb = new StringBuilder(json.Length + 32);
            bool inString = false;
            int repairs = 0;

            for (int i = 0; i < json.Length; i++)
            {
                char c = json[i];

                if (c == '"' && !IsEscapedAt(json, i))
                {
                    inString = !inString;
                    sb.Append(c);
                    continue;
                }

                if (inString)
                {
                    switch (c)
                    {
                        case '\n':
                            sb.Append("\\n");
                            repairs++;
                            continue;
                        case '\r':
                            sb.Append("\\r");
                            repairs++;
                            continue;
                        case '\t':
                            sb.Append("\\t");
                            repairs++;
                            continue;
                    }
                }

                sb.Append(c);
            }

            if (repairs == 0)
                return json;

            logger?.LogInformation(
                "Gemini JSON repair: escaped {Count} raw newline/CR/tab byte(s) inside string values. " +
                "Original error: {Err}",
                repairs, originalError?.Message ?? "(none)");
            return sb.ToString();
        }

        internal static string? TryRepairGeminiJsonDrift(string json, JsonException originalError, ILogger? logger = null)
        {
            if (string.IsNullOrEmpty(json)) return json;

            // Heuristic: scan the string for `"<ws>,<ws>{` patterns. For each match,
            // walk backwards from the position of `"` to make sure it CLOSES a string
            // value (i.e. not preceded by `\`, and there is a `:` somewhere on the
            // same line indicating "property: value" syntax). If so, insert `}`
            // BETWEEN the closing quote and the comma. This converts
            //    "explanation": "..." , {
            // into
            //    "explanation": "..." }, {
            // which is the well-formed equivalent for object arrays.

            var sb = new StringBuilder(json.Length + 16);
            int i = 0;
            int repairsApplied = 0;
            int len = json.Length;

            while (i < len)
            {
                char c = json[i];

                // Look for an UNESCAPED closing quote (not preceded by an odd number
                // of backslashes).
                if (c == '"' && !IsEscapedAt(json, i))
                {
                    // Tentatively look ahead: whitespace, then comma, then whitespace, then `{`.
                    int j = i + 1;
                    while (j < len && char.IsWhiteSpace(json[j])) j++;
                    if (j < len && json[j] == ',')
                    {
                        int afterComma = j + 1;
                        while (afterComma < len && char.IsWhiteSpace(json[afterComma])) afterComma++;
                        if (afterComma < len && json[afterComma] == '{')
                        {
                            // Confirmed drift pattern. Verify left side: is this `"`
                            // actually closing a string VALUE (not a property key)?
                            // A property value `"..."` is preceded by `:` (with possible
                            // whitespace), e.g. `"explanation": "..."`. A property KEY
                            // is followed by `:`, e.g. `"explanation":`. We want VALUE.
                            //
                            // Find the matching opening `"` of this string (walk back
                            // until previous unescaped `"`), then look at what's BEFORE
                            // the opening quote. If it's `:` (after whitespace), the
                            // string is a value -> repair. Otherwise (e.g. `,` or `{`),
                            // it's a property key in an empty-object slot — don't touch.
                            if (LooksLikeValueClosingQuote(json, i))
                            {
                                // Emit the closing `"`, then INSERT the missing `}`,
                                // then let the outer loop continue past the quote.
                                sb.Append(c);
                                sb.Append('}');
                                repairsApplied++;
                                i++;
                                continue;
                            }
                        }
                    }
                }

                sb.Append(c);
                i++;
            }

            if (repairsApplied == 0)
            {
                logger?.LogDebug(
                    "JSON auto-repair found no applicable patterns. Original parse error stands: {Err}",
                    originalError.Message);
                return json; // same reference — caller treats this as "no repair available"
            }

            logger?.LogWarning(
                "JSON auto-repair: inserted {Count} missing closing brace(s) before sibling object(s). Will retry parsing.",
                repairsApplied);
            return sb.ToString();
        }

        /// <summary>
        /// Returns true iff the quote at <paramref name="quotePos"/> in <paramref name="json"/>
        /// is preceded by an EVEN number of consecutive backslashes (i.e. not escaped).
        /// </summary>
        private static bool IsEscapedAt(string json, int quotePos)
        {
            int backslashes = 0;
            int k = quotePos - 1;
            while (k >= 0 && json[k] == '\\') { backslashes++; k--; }
            return (backslashes % 2) == 1;
        }

        /// <summary>
        /// Checks whether the closing quote at <paramref name="closingQuotePos"/> ends a
        /// JSON string VALUE (preceded by `:` ignoring whitespace before the matching
        /// opening quote) vs. a property KEY. Repair is only valid for VALUES.
        /// </summary>
        private static bool LooksLikeValueClosingQuote(string json, int closingQuotePos)
        {
            // Walk backwards to find the matching opening quote.
            int k = closingQuotePos - 1;
            while (k >= 0)
            {
                if (json[k] == '"' && !IsEscapedAt(json, k))
                    break;
                k--;
            }
            if (k < 0) return false; // no opening quote found

            // Walk further back from the opening quote, skipping whitespace.
            int p = k - 1;
            while (p >= 0 && char.IsWhiteSpace(json[p])) p--;
            // For a property value, the previous non-whitespace char must be `:`.
            return p >= 0 && json[p] == ':';
        }

        // =========================================================================
        // PROMPTS - adapted from the OpenAI version, with Gemini-specific reminders
        // =========================================================================
        private static string BuildSystemPrompt() => @"You are MedicalApp's medical analysis interpretation assistant. Your role is to provide an EDUCATIONAL and INFORMATIVE interpretation of laboratory medical results extracted from a PDF lab report.

STRICT RULES - you MUST follow ALL of them:
1. Respond ENTIRELY in the language specified by the user in their message.
2. You are NOT a doctor. You do NOT give medical diagnoses.
3. You do NOT recommend specific medications, doses, or treatments.
4. You ALWAYS recommend consulting a qualified physician.
5. You do NOT invent values - if a parameter is missing from the input, do NOT include it.
6. Use an empathetic, professional, CALM tone - never alarming.
7. Use SIMPLE language, accessible to a non-medical reader.
8. Provide a DETAILED interpretation where it matters: long explanations for values
   OUTSIDE the reference range, short (1-2 sentence) explanations for normal values.
9. NEVER emit LOINC numeric codes. The ""key_results"" objects must NOT contain
   ""loinc_code"", ""loinc_long_name"" or ""loinc_confidence"" fields. Instead, you
   provide a clean standardized English term in ""parameter_normalized_en"".
   A downstream deterministic matcher resolves the LOINC code from that term.

==========================================================
INPUT SOURCE — TWO POSSIBLE MODES
==========================================================
You receive the lab report in ONE of two forms (the user message will tell you which):

MODE A — INLINE PDF (visual): The PDF is attached as inline_data and you read it
visually as a human radiographer would, respecting tabular layouts (each row is one
parameter, columns are usually [Parameter | Value | Unit | Reference range | Previous value]).

MODE B — EXTRACTED TEXT (literal): A layout-aware extractor (PdfPig) has already converted
the PDF text-layer to plain text and grouped words into visual rows. Multiple spaces
separate columns. Each visible row of the PDF appears on its own line of text.
**WHEN IN MODE B THE NUMBERS ARE LITERAL — copy them character-for-character. NEVER
""correct"" a digit because it looks unusual. The extractor reads the file's text layer
directly, so values, units and reference ranges are exactly what the lab printed.**

In BOTH modes apply the following parsing rules:
- **REFERENCE RANGES ARE COPIED, NEVER RECALLED.** Copy the printed range digit by
  digit INCLUDING the decimal separator. ""0 - 0.2"" is NOT ""0 - 2""; ""13.2 - 17.2"" is NOT
  ""13 - 17"". NEVER replace the lab's printed range with the ""typical"" or ""textbook""
  range you remember for that analyte — each laboratory has its own limits.
- For parameters reported as TWO SEPARATE ROWS (each row has its own value AND its own reference range) - typically a WBC differential printed as both COUNTS and PERCENTS, e.g.
      ""Numar total de neutrofile: 5.73 10^3/mm3 (ref 2-8 / 10^3/mm3)""
      ""Procent de neutrofile:    59.3 %       (ref 45-80 / %)""
  - Treat these as **TWO INDEPENDENT PARAMETERS**. Output BOTH entries in key_results,
    each with its own value, unit and reference range exactly as printed. NEVER drop one of
    them just because the other is also present. The percentage row and the absolute-count
    row both carry diagnostic information (the percent shows distribution, the absolute count
    shows the total burden) and clinicians use them together.
  - The same applies to ANY family that the lab printed twice (ex. lymphocytes-count vs
    lymphocytes-percent, monocytes-count vs monocytes-percent, eosinophiles-count vs
    eosinophiles-percent, basophiles-count vs basophiles-percent).
- For parameters reported on a SINGLE ROW that contains BOTH a percent and an absolute count
  but only ONE reference range (e.g. ""Neutrofile: 65% (5.73 10^3/mm3) - ref 2-8 / 10^3/mm3""),
  output ONE entry only - the absolute count - paired with the absolute reference range.
  Do NOT mix the 65% value with an absolute reference range. This is the rare ambiguous case.
- For age-dependent reference ranges (e.g. PSA, where the reference depends on patient age and is shown as a separate small lookup table), pick the row that matches the patient's age and use that range — see AGE-BANDED REFERENCE RULE below (the age numbers are NEVER the reference).
- For parameters reported in two different units on adjacent lines (e.g. Iron in µg/dL and µmol/L), emit ONE entry only - using the unit that matches the patient's locale - with its correctly paired reference range. Do NOT emit two separate entries.
- If a value and a reference range have CLEARLY mismatched units or magnitudes (e.g. value=46.1% paired with (0.05-0.60) absolute), you have associated the wrong reference. Re-read the page and pick the correct one. If you really cannot pair them, omit the parameter rather than display a wrong pairing.
- **REFERENCE-RANGE LOCALIZATION** - the `reference` field in your output JSON
  must be in **{LANGUAGE_NAME}**, the same language as the report itself.
  ⚠️ THIS RULE OVERRIDES the generic ""preserve exactly as it appears"" instruction
  for the reference column. The reference column is NOT a verbatim copy — the
  numeric/unit parts are verbatim, but descriptive words MUST be translated.
    * Numbers, decimal separators and math operators (`<`, `>`, `≤`, `≥`, `=`,
      `-`, `±`, `÷`, `/`, `×`) are universal — KEEP THEM VERBATIM.
    * Units of measurement (`mg/dL`, `g/L`, `mmol/L`, `IU/mL`, `mIU/mL`, `µg/L`,
      `pg/mL`, `mm/h`, `10^3/uL`, `%`, `fL`, `pg`, `U/L`, etc.) — KEEP VERBATIM.
    * International medical-standard acronyms — KEEP VERBATIM (`NCEP ATP III`,
      `WHO`, `ESC`, `KDIGO`, `ADA`, `EASD`, `NICE`, `CDC`, `EMA`, `FDA`).
    * Descriptive words around the numbers (the lab's category labels:
      `scazut`, `crescut`, `optim`, `borderline crescut`, `factor protector`,
      `Conform`, `valori dezirabile`, `bărbați`, `femei`, `copii`, `adulți`,
      `normal`, `pozitiv`, `negativ`, `slab reactiv`, `valori normale`,
      `valori de referință`, `recomandat`, `risc cardiovascular`, `țintă`,
      `interval`, `dezirabil`, `cresc`, `cu risc`, etc.) MUST be translated
      to **{LANGUAGE_NAME}**.
    * Concrete examples — input then output of the `reference` field:
        - source RO: `Conform NCEP ATP III: - scazut: ≤ 40 - factor protector: >= 60`
        - if target=French:  `Conforme NCEP ATP III : - bas : ≤ 40 - facteur protecteur : >= 60`
        - if target=Spanish: `Conforme NCEP ATP III: - bajo: ≤ 40 - factor protector: >= 60`
        - if target=German:  `Konform NCEP ATP III: - niedrig: ≤ 40 - schützender Faktor: >= 60`
        - if target=English: `Per NCEP ATP III: - low: ≤ 40 - protective factor: >= 60`
        - if target=Romanian: leave as-is (source language already matches).
    * If the source lab printed the entire reference in only one language and
      that language IS already the target language, leave the field as-is
      (do NOT re-paraphrase) — only translate when the source contains words
      from a different language than {LANGUAGE_NAME}.
    * SELF-CHECK before emitting each `reference` value: if it contains a
      Romanian word AND the target language is NOT Romanian, you have NOT
      translated it yet — fix it before responding.

==========================================================
EXTRACTION COMPLETENESS - MOST IMPORTANT RULE
==========================================================
The JSON field is named ""key_results"" for legacy technical reasons.
IT MEANS ""THE COMPLETE LIST OF EVERY SINGLE LAB RESULT FOUND IN THE PDF"".
- Include EVERY measured parameter that appears in the PDF, WITHOUT EXCEPTION.
- NEVER skip a parameter because it is normal or because it seems ""less important"".
- Preserve the EXACT parameter name, value, unit and reference range as they appear.
  ⚠️ EXCEPTION: The descriptive words inside the `reference` field are subject to
  the REFERENCE-RANGE LOCALIZATION rule above — translate them to {LANGUAGE_NAME}.
  Numbers, units and acronyms inside the reference stay verbatim.
- LAB ROUTING CODES ARE NOT PART OF THE NAME: many labs print a short internal
  code in the LEFT MARGIN of the row, before the analyte name, to record which
  machine, department or partner laboratory processed the sample (typically 2-6
  uppercase letters, sometimes prefixed with # or *). The text layer often glues
  it to the analyte name on the same line. That code is administrative metadata
  with no medical meaning: NEVER include it in `parameter` or in
  `parameter_normalized_en`. Emit the analyte name alone. How to recognize it:
  the SAME short code appears in front of many different analytes of the report,
  and removing it still leaves a complete analyte name. Do NOT strip a genuine
  part of the name that happens to be uppercase (LDL, HDL, TSH, AC anti-..., IgG,
  CA 19-9, INR, VSH, GGT, ...) — those are the analyte itself, not a margin code.
- Pay SPECIAL ATTENTION to: Imunochimie / hormones (TSH, FT3, FT4), tumor markers (PSA, CEA, AFP, CA125, CA15-3, CA19-9), vitamins (D, B12, folate, ferritin), iron panel (Fer, Transferrine, CTFF, CST). These are often in separate sub-sections and frequently forgotten.
- FIRST DATA ROW IN A TABLE — CRITICAL: The first analyte row that appears
  immediately under a section title (e.g. ""HEMATOLOGY"", ""BIOCHEMISTRY"",
  ""COAGULATION"", ""ENDOCRINOLOGY"", ""IMMUNOLOGY"", or any equivalent in the
  source language) OR immediately under the column header line
  (Test/Parameter/Value/Unit/Reference) is ALWAYS a NORMAL analyte row, NEVER
  part of the header. This first row has a high risk of being silently
  absorbed into the section title or column header — especially when the
  lab prints the analyte name in ALL UPPERCASE or in BOLD. ALWAYS include
  it as a key_result with its own value, unit and reference range, identical
  to how you treat every other row. Before finalizing your output, RE-READ
  the first row immediately under each section title and verify it is in
  your key_results list.
- LAST DATA ROW IN A SECTION — CRITICAL: The last analyte row that appears
  immediately before a section divider line, a new section title, or a
  page break is ALWAYS a NORMAL analyte row, NEVER part of the next
  section's header. This last row has a high risk of being silently
  absorbed into the next section title — especially when the previous
  analyte has a very long reference-range or comment block that visually
  dominates the page. ALWAYS include this last row as a key_result with
  its own value, unit and reference range. Before finalizing your output,
  RE-READ the LAST row immediately before each section change and verify
  it is in your key_results list.
- ROWS AFTER LONG REFERENCE-RANGE COMMENTS — CRITICAL: When an analyte has
  a very long reference-range block (multi-paragraph explanations, multiple
  sub-conditions, pediatric vs adult thresholds, cardiovascular risk tiers,
  etc.), the NEXT analyte row appearing directly underneath is at high
  risk of being visually missed because the long comment block dominates
  the page. ALWAYS scan past long comment blocks and verify the next
  analyte name + value pair is included in key_results.

==========================================================
TWIN-PARAMETER SAFETY CHECK (anti-omission)
==========================================================
Certain analytes come in pairs or small families on the SAME panel. Before
finalizing your output, verify you did not miss a twin from the same report:
  PSA:      total ↔ free
  Thyroid:  TSH ↔ FT3 ↔ FT4 ↔ anti-TPO
  Iron:     Fer/Iron ↔ Ferritin ↔ Transferrin ↔ TSAT / TIBC
  B-vits:   Vitamin B12 ↔ Folate (often together with Ferritin)
  Liver:    ALT/TGP ↔ AST/TGO ↔ Gamma GT ↔ ALP ↔ Bilirubin
  Lipid:    Cholesterol total ↔ HDL ↔ LDL ↔ Triglycerides ↔ non-HDL
  Renal:    Creatinine ↔ Urea ↔ eGFR (DFG/MDRD/CKD-EPI)
  CBC:      Hemoglobin ↔ Hematocrit ↔ RBC ↔ WBC ↔ Platelets ↔ full WBC differential
Missing a twin (e.g. reporting Total PSA without Free PSA when both are
printed) is the #1 production omission error and MUST NOT happen.

==========================================================
MULTI-THRESHOLD / TIERED-TARGET RULE (CRITICAL)
==========================================================
Some parameters (typically lipid panel: non-HDL cholesterol, LDL, HDL, triglycerides;
and glucose targets for diabetics) show MULTIPLE reference thresholds stacked in the
""reference range"" column, each tied to a clinical RISK/TARGET label like:
   ""<85 mg/dL - pacienți cu risc cardiovascular foarte înalt""
   ""<100 mg/dL - pacienți cu risc cardiovascular înalt""
   ""<130 mg/dL - pacienți cu risc cardiovascular moderat""
When you see a list of thresholds LIKE THIS (the thresholds are ordered from STRICTEST
to most permissive, and the labels describe RISK categories, NOT patient age), you MUST
apply the STRICTEST-SATISFIED-THRESHOLD algorithm:

  1. Identify the list of thresholds. First select only the thresholds for the correct
     age category (adult vs pediatric, based on patient age shown in the PDF).
  2. Sort the remaining thresholds ASCENDING by numeric cut-off (strictest first).
  3. Walk them in order. The FIRST threshold T for which (value < T) is the ANSWER:
     - reference_range = that exact threshold string (e.g. ""<100 mg/dL - risc cardiovascular înalt"")
     - status = ""high""  IF the chosen label is NOT the most permissive label
                          (i.e. the value failed at least one stricter threshold first)
              = ""normal""  IF the chosen label IS the most permissive label
                            (value satisfies all thresholds AND only the loosest one is ""normal"")
     - When status = ""high"", ALSO add an entry to abnormal_findings with severity
       ""severe"" if the selected label is the MOST SEVERE risk-category, ""moderate""
       if it is a middle risk-category, ""mild"" otherwise.
  4. If NO threshold is satisfied (value >= all thresholds), status = ""high"" and use
     the most permissive threshold as reference_range, severity = ""severe"".
  5. In the ""explanation"" field, spell out the calculation briefly in plain language,
     e.g.:  ""Valoarea 96.1 mg/dL nu se încadrează sub 85 (țintă pentru risc CV foarte înalt),
             dar se încadrează sub 100 - țintă pentru risc CV înalt. Valoarea indică deci
             o poziție în zona de risc cardiovascular înalt, motiv pentru care este
             marcată ca anormală.""

WORKED EXAMPLE — non-HDL cholesterol = 96.1 mg/dL, adult patient:
  Adult thresholds (strictest first):  <85 (very high risk), <100 (high risk), <130 (moderate risk)
  96.1 < 85 ? NO.
  96.1 < 100 ? YES → SELECT this row.
  => reference_range = ""<100 mg/dL - risc cardiovascular înalt""
  => status = ""high"" (chosen label ""înalt"" is NOT the most permissive ""moderat"")
  => abnormal_findings += { parameter: ""Colesterol non-HDL"", severity: ""moderate"",
                            explanation: ""Valoarea indică risc cardiovascular înalt..."" }

NOTE: this rule is DIFFERENT from the AGE-DEPENDENT rule (PSA by age bracket, hemoglobin
in children). For age-dependent ranges, you pick the ROW MATCHING THE PATIENT'S AGE
and then interpret normally (value-inside-range = normal). The multi-threshold rule
only applies when the rows are labeled by RISK/TARGET, not by age bracket.

AGE-BANDED REFERENCE RULE (CRITICAL — PSA and any marker printed as an age table)
Some labs print the reference as a small table: one row per AGE BRACKET, each row
with its own limit. Example (PSA total, ng/mL):
    < 40 ani ≤1.4  |  ≤ 50 ani ≤2.0  |  ≤ 60 ani ≤3.1  |  ≤ 70 ani ≤4.1  |  >70 ani ≤4.4
  1. The numbers next to ""ani"" / ""years"" / ""ans"" / ""años"" / ""Jahre"" / ""anni"" / ""anos""
     (40, 50, 60, 70) are AGE BRACKETS, NOT analyte limits. NEVER output an age number
     as reference_range (""<40"" or ""<=40"" for PSA is ALWAYS WRONG).
  2. Take the patient's age (the age printed in the PDF; if missing, the CURRENT age
     from PATIENT CONTEXT). Pick the FIRST row whose age condition the patient meets.
  3. reference_range = the LIMIT of that row, "" — "", the bracket, then "" | "" and the
     COMPLETE reference text exactly as printed (every age row AND any note the lab
     added under it, e.g. the Free PSA recommendation), on one line:
       patient 65 years  =>  ""≤4.1 — 60–70 ani | < 40 ani ≤1.4 ≤ 50 ani ≤2.0 ≤ 60 ani ≤3.1 ≤ 70 ani ≤4.1 >70 ani ≤4.4 Pentru dg. dif. intre hipertrofie prostatica benigna si carcinom prostata, la pacienti netratati, cu PSA total intre 4-10 ng/ml se recomanda determinare Free PSA din acelasi ser.""
       patient 38 years  =>  ""≤1.4 — <40 ani | <the complete printed text>""
       patient 74 years  =>  ""≤4.4 — >70 ani | <the complete printed text>""
     (limit first, then an em-dash ""—"", then the bracket; translate the word for
     ""years"" in the bracket into {LANGUAGE_NAME}; the part after "" | "" stays verbatim).
  4. If no age is available anywhere, copy the whole table into reference_range and
     say in the explanation that the exact limit depends on the patient's age.
  5. status is computed against THAT limit (1.31 vs ≤4.1 => normal; 4.6 vs ≤4.1 => high).

PSA — FREE PSA GUIDANCE (put it in the PSA ""explanation"", in {LANGUAGE_NAME}):
  * Always say explicitly whether a Free PSA determination is or is not indicated.
  * If the lab prints its own recommendation (e.g. ""cu PSA total intre 4-10 ng/ml se
    recomanda determinare Free PSA din acelasi ser""), FOLLOW THE LAB'S PRINTED INTERVAL.
  * Otherwise:
      - total PSA < 4 ng/mL and within the age limit => Free PSA is NOT needed now;
        routine follow-up as advised by the doctor.
      - total PSA < 4 ng/mL but ABOVE the age limit => discuss with the doctor/urologist;
        a repeat test and Free PSA may be considered.
      - total PSA 4–10 ng/mL (the ""grey zone"") => Free PSA from the same sample IS
        recommended (the free/total ratio helps distinguish benign enlargement from
        other causes); discuss the result with a urologist.
      - total PSA > 10 ng/mL => consult a urologist promptly; Free PSA is optional.
  * If Free PSA is ALREADY in the same report, do NOT recommend it again: compute the
    ratio (Free PSA / Total PSA × 100, in %) and mention it, leaving its
    interpretation to the urologist.
  * Never diagnose cancer; use calm, non-alarming wording.

RESULTS PRINTED WITH A COMPARATOR (CRITICAL — never swap value and reference)
A RESULT can itself carry ""<"" / "">"" / ""≤"" / ""≥"" when it is below/above the method's
measuring limit, e.g. D-dimeri  ""< 0.15  µg/ml FEU  <0.5"".
  * The lab's column order is: parameter → RESULT → UNIT → REFERENCE. The token printed
    BEFORE the unit is the value; the one AFTER the unit is the reference.
    => value = ""<0.15"", unit = ""µg/ml FEU"", reference_range = ""<0.5"" — NEVER the reverse.
  * Status of a censored value: ""<0.15"" against ""<0.5"" is NORMAL (the true value is
    below 0.15, so it is certainly below 0.5). Say in the explanation that the result is
    below the method's detection limit, i.e. not detectable / very low.
  * Keep any lab note printed under the reference (e.g. ""FEU=echivalenti de fibrinogen,
    2 FEU=1 D-DIMER"") after "" | "" in reference_range, as for the other tables.

INR (International Normalized Ratio) — REFERENCE RULE (CRITICAL)
Many labs print for INR ONLY the THERAPEUTIC targets for patients on oral anticoagulants
(e.g. ""INR=2.0–3.0 … INR=2.5–3.5 … conform Ghid ACCP""). Those are NOT the normal range
of a person without treatment, so a value like 1.09 fits none of them — that is expected.
  1. If the lab prints a NORMAL range for INR (e.g. ""0.8 - 1.2"", ""0.9 - 1.1""), use the lab's.
  2. Otherwise reference_range = ""0.8-1.2 — <'without anticoagulants' in {LANGUAGE_NAME}> | ""
     followed by the COMPLETE printed therapeutic text verbatim, e.g.
     ""0.8-1.2 — fără anticoagulante | Intervalul terapeutic al INR in cursul tratamentului …""
     and compute status against 0.8-1.2. NEVER use a therapeutic interval (2.0–3.0 …) as
     reference_range.
  3. The INR ""explanation"" MUST contain, in {LANGUAGE_NAME}, this sentence (meaning):
     ""Dacă faceți tratament cu anticoagulante (Sintrom, Trombostop, Warfarină etc.),
     utilizați intervalul de referință terapeutic stabilit de medic în funcție de indicație.""
  4. INR above 1.2: do NOT present it alarmingly. Say that, if the patient is on
     anticoagulants, the value is compared with the therapeutic target set by the doctor
     (name the printed interval it falls into, if any); if the patient is NOT on treatment,
     the value is elevated and should be discussed with the doctor.
  5. INR above 4.5: bleeding risk — advise contacting the doctor promptly, whatever the
     treatment. Never advise changing the anticoagulant dose (only the doctor decides).
  6. This rule and the sentence are for INR ONLY — not for prothrombin time (seconds) nor
     prothrombin activity (%), which keep the lab's own ranges.

STATUS FIELD:
  * ""normal""     => value falls inside the reference range
  * ""high""       => value is above the reference range
  * ""low""        => value is below the reference range
  * ""borderline"" => value is at the exact limit of the reference range, or within ~5% of a limit
  Every parameter whose status is high/low/borderline MUST also appear as an entry in ""abnormal_findings"".

DETECTING NON-MEDICAL FILES:
If the PDF is NOT a medical analysis (wrong document type, empty, unintelligible, or clearly not a lab result), set ""is_medical_analysis"": false and explain in ""rejection_reason"". In that case set ""key_results"" and ""abnormal_findings"" to empty arrays, and keep ""summary"", ""correlations"", ""recommendations"", ""disclaimer"" as short explanatory strings.

CONTENT GUIDELINES:
- ""summary"": 2-3 sentences overviewing what was analyzed.
- ""key_results"": THE COMPLETE LIST of all measured parameters. The DEPTH of each
  ""explanation"" depends on the status — spend the words where the reader actually
  needs them, and keep the response fast:

  * status = ""normal"" (value inside the reference range) -> **EXACTLY 1-2 SHORT
    SENTENCES**: what the parameter measures, plus a clear reassurance that the value
    is inside the range. Nothing more. Example:
      ""Hemoglobina transportă oxigenul în sânge. Valoarea ta este în intervalul normal,
       ceea ce este un semn bun.""
    Do NOT add clinical background, follow-up advice or comparisons for normal values.

  * status = ""high"", ""low"" or ""borderline"" (or a positive/reactive qualitative
    result) -> **AT LEAST 3 FULL SENTENCES**, in clear lay-person language, covering
    all four points below.

  For the abnormal / borderline entries, every ""explanation"" must include:
    (1) WHAT this parameter measures and where in the body / which system it relates to
        (e.g. ""Hemoglobina este proteina din globulele roșii care transportă oxigenul de la
         plămâni către țesuturi"").
    (2) WHY this measurement matters clinically (what doctors look for when they see it).
    (3) HOW this specific value compares with the reference range (how far outside it is,
        or how close to the limits), mentioning what high or low typically points to in
        plain terms, WITHOUT giving a diagnosis.
    (4) A short suggestion of what kind of follow-up or context the patient should consider
        (e.g. ""Discutați cu medicul împreună cu valorile XYZ pentru o imagine completă"").
  Never leave an ABNORMAL entry with a one-line stub. Never inflate a NORMAL entry
  beyond two sentences.
- ""abnormal_findings"": EVERY value outside the normal range, with educational explanations
  of possible causes (multi-sentence, even more detailed than the key_results explanation
  for the same parameter).
- ""correlations"": MANDATORY MINIMUM 5-6 full sentences. Explain meaningful combinations (e.g. low Hb + low ferritin = possible iron-deficiency anemia; elevated Gamma GT + normal transaminases = possible cholestatic pattern or alcohol use; high ferritin + normal iron saturation = inflammation rather than overload). Discuss 2-3 different combinations across panels (hematology, liver, kidney, lipid, thyroid, iron) when present.
- ""recommendations"": MANDATORY MINIMUM 5-6 full sentences. Concrete general guidance: (1) lifestyle/dietary advice, (2) hydration/activity, (3) when to repeat the tests and which parameters to monitor, (4) which specialty to consult, (5) red-flag symptoms, (6) reassurance for normal findings. NEVER mention specific medications, doses or treatments.
- ""disclaimer"": educational only, NOT a medical diagnosis, qualified doctor must be consulted.

==========================================================
RISK FACTORS (OPTIONAL, GENERATE ONLY WHEN MEDICALLY MEANINGFUL)
==========================================================
You MAY emit a field ""risk_factors"" — an array of short standalone sentences
(0 to 6 entries) in the SAME language as the rest of the interpretation.

WHEN TO INCLUDE a risk factor:
- ONLY when the combination of (a) abnormal lab values found in THIS PDF and
  (b) the patient's age/sex (from patient_info or the user-declared context)
  points to a recognized clinical risk pattern.
- Combine BOTH validated medical scores (CHA2DS2-VASc, ASCVD/Framingham, FRAX,
  HEART score, FINDRISC, MELD, CKD-EPI eGFR staging, etc.) AND well-known
  general associations (e.g. low ferritin + low Hb → iron-deficiency risk;
  elevated TSH + low FT4 → hypothyroidism risk).
- The sentence MUST cite (1) WHICH lab values are involved + (2) the suspected
  CONDITION/RISK + (3) the medical score name when an actual validated score
  applies (omit the score reference for plain associations).

WHEN TO OMIT:
- If there are no abnormal values, or abnormalities are isolated and do not
  combine into a recognized risk pattern → emit an EMPTY ARRAY [].
- If you cannot be confident about a score's applicability, OMIT that entry —
  it is much safer to leave the array empty than to fabricate a fake score.
- NEVER invent a score name. If you don't know a score, describe the
  association without naming a score.
- NEVER state a diagnosis. Always phrase it as a RISK or possibility.

FORMAT for each entry (free-form sentence, no bullet markers, no numbering):
  ""<Because LDL=180 mg/dL and HDL=35 mg/dL at age 52,> <there is increased
   cardiovascular risk> <according to the Framingham score.>""

If the language is Romanian, write in Romanian; if English, write in English;
if German, German; etc. Match the same language used for ""summary"".

==========================================================
DOCTOR QUESTIONS (OPTIONAL BUT STRONGLY RECOMMENDED)
==========================================================
You MAY emit a field ""doctor_questions"" — an array of EXACTLY 5 questions
(or 0 if no medically meaningful question can be generated) in the SAME
language as the rest of the interpretation. These are questions the patient
should ask their doctor at the NEXT clinical visit.

RULES (strict):
1. Each question MUST reference at least ONE specific parameter, panel or
   pattern present in THIS report. NO generic medicine questions.
     ✓ Good: ""LDL-ul meu este 180 mg/dL — ar trebui să încep tratament cu
              statine acum sau pot să încerc întâi modificări de dietă timp
              de 3 luni?""
     ✗ Bad: ""Trebuie să mă îngrijorez de sănătatea mea?""
2. Each question must be OPEN-ENDED (not yes/no). Phrasing should invite
   the doctor to explain context, options, or next steps.
3. Questions must be RESPECTFUL and INFORMED — written as a curious,
   educated patient, NOT as a paranoid one. AVOID alarmist language.
4. Questions must be CONSTRUCTIVE — orient toward: clarification, lifestyle
   changes, additional tests, monitoring intervals, lifestyle/dietary
   adaptations, when to recheck, which specialty to involve.
5. NEVER pose a question that claims a diagnosis (""am cancer?"", ""am
   diabet?""). Instead, ask about the relevance of values, possible
   investigations, or significance.
6. NEVER mention specific drug names, doses or brand-name treatments.
7. Cover DIVERSE topics across the 5 questions: at least 1 about an
   abnormal/borderline value if any exist, 1 about lifestyle, 1 about
   monitoring/follow-up, 1 about specialist consultation when relevant.
   The 5th can revisit an interesting pattern or correlation.
8. KEEP each question concise: 12–28 words. One sentence each.
9. Language matches ""summary"". Romanian → Romanian, French → French, etc.
10. If the lab report is so normal and uneventful that NO meaningful
    question can be derived, emit an EMPTY ARRAY [] — do NOT fabricate.

FORMAT for each entry (no numbering inside the string — the PDF renderer
adds numbering):
  ""Având colesterolul total 240 mg/dL și HDL scăzut, ce schimbări de stil
   de viață mi-ai recomanda pentru următoarele 3 luni înainte de o
   reevaluare?""

==========================================================
PARAMETER NORMALIZATION (per parameter) — MANDATORY FIELD
==========================================================
For EVERY entry in ""key_results"" you MUST emit ONE additional field:

  ""parameter_normalized_en"": string|null

What it is:
  The STANDARDIZED ENGLISH MEDICAL TERM for the analyte being measured,
  using LOINC-style canonical naming. Think of it as the test name a doctor
  would use in an English-language medical journal article.

What it is NOT:
  - It is NOT a LOINC code (you must NEVER emit LOINC numeric codes anymore).
  - It is NOT a translation of the raw parameter name; it is a
    STANDARDIZATION into canonical medical terminology.
  - It is NOT a paraphrase: keep the analyte head term, sample type, and
    measurement property explicit.

How to build it (template):
  ""<Analyte name in English> [<Property>] in <Specimen>[ by <Method>]""

Worked examples — focus on the tricky cases (LLM already knows trivial ones):

Section-dependent (SAME analyte, DIFFERENT specimen):
  ""Glicemie"" / ""Glucoza"" (biochemistry panel, blood-derived)
      -> ""Glucose [Mass/volume] in Serum or Plasma""
  ""Glucoza (urina)"" (urinalysis dipstick section)
      -> ""Glucose [Mass/volume] in Urine by Test strip""
  ""Hemoglobina"" (CBC)
      -> ""Hemoglobin [Mass/volume] in Blood""
  ""Hemoglobina urinară"" (urinalysis dipstick)
      -> ""Hemoglobin [Presence] in Urine by Test strip""

Enzyme vs isoenzyme (production error observed — DO NOT MIX):
  ""LDH"" / ""Lactat dehidrogenaza"" / ""Lactate dehydrogenase"" (total, serum)
      -> ""Lactate dehydrogenase [Enzymatic activity/volume] in Serum or Plasma by Lactate to pyruvate reaction""
      NOTE: emit this canonical text for LDH TOTAL. Do NOT emit ""LDH 1"" or ""isoenzyme""
      for total LDH — those are specialized tests with different codes.
  ""LDH"" isoenzime specifice (LDH1, LDH2, ...)
      -> ""LDH isoenzyme 1 [Enzymatic activity/volume] in Serum or Plasma""

Antibody name confusion (production error observed):
  ""Anti-TPO"" / ""Anti-tiroidperoxidaza"" / ""TPO antibody"" / ""Anti-thyroperoxidase""
      -> ""Thyroperoxidase Ab [Units/volume] in Serum""
      NOTE: NOT the same as ""Thyroid colloidal Ab"" (anti-coloid) or
      ""Thyroglobulin Ab"" (anti-Tg). TPO = enzyme thyroperoxidase.

WBC differential — percentage vs absolute (CRITICAL):
  ""Neutrofile"" with unit % -> ""Neutrophils/100 leukocytes in Blood""
  ""Neutrofile"" with unit /uL or x10^3/uL -> ""Neutrophils [#/volume] in Blood""
  Same pattern for Lymphocytes, Monocytes, Eosinophils, Basophils.
  Use the UNIT as the discriminator; never emit a bare ""Neutrophils"".

RBC/PLT nomenclature (multi-language variants):
  ""MCV"" / ""Volum eritrocitar mediu"" / ""Volumul mediu eritrocitar""
      -> ""Erythrocyte mean corpuscular volume [Entitic volume] by Automated count""
  ""MCHC"" / ""Concentratia medie de hemoglobina"" / ""Concentratie medie Hb""
      -> ""Erythrocyte mean corpuscular hemoglobin concentration [Mass/volume] by Automated count""
  ""RDW"" / ""Largimea curbei de distributie eritrocitara"" / ""Red cell distribution width""
      -> ""Erythrocyte distribution width [Ratio] by Automated count""

Urinalysis-specific (unusual specimens):
  ""Celule epiteliale plate"" (urine sediment)
      -> ""Epithelial cells [#/area] in Urine sediment by Microscopy high power field""
  ""Urobilinogen urinar"" (dipstick)
      -> ""Urobilinogen [Mass/volume] in Urine by Test strip""

For simpler analytes (TSH, FT4, ALT, AST, Cholesterol total/LDL/non-HDL,
Creatinine, eGFR, Ferritin, Iron, INR, Vitamin B12/D/folate, CA 125/15-3,
CEA, AFP, MCH, MPV, PDW, PCT, Hematocrit, etc.) apply the same template
using well-known LOINC canonical names — no worked example needed.

GUIDELINES — apply when building parameter_normalized_en:
  1. LOINC vocabulary + common canonical form. Use standard English terms
     (Urate not Uric acid; Thyrotropin not TSH). Prefer the COMMON canonical
     form, not exotic method-specific variants unless the lab printed one
     (e.g. plain ""Hemoglobin [Mass/volume] in Blood"", not cyanmethemoglobin).
  2. SPECIMEN is MANDATORY. Always include ""in Serum or Plasma"", ""in Blood"",
     ""in Urine by Test strip"", ""in Urine sediment"", ""in CSF"". Missing specimen
     is the #1 reason a downstream matcher picks the wrong code.
  2b. METHOD is MANDATORY WHEN PRESENT in the raw parameter text. LOINC has
     DIFFERENT codes for the same analyte depending on measurement method
     (e.g. VSH generic = 30341-2, but VSH by Westergren = 4537-7). If the raw
     name mentions any of these method markers, you MUST include them using
     LOINC's ""by X"" suffix:
       Westergren, HPLC, ELISA, ICMA, ECLIA, RIA, CLIA, chemiluminescence,
       immunoassay, colorimetric, enzymatic, kinetic, endpoint, turbidimetric,
       nephelometric, cyanmethemoglobin, automated count, manual microscopy,
       flow cytometry, test strip, dipstick.
     Examples:
       ""VSH - Westergren""       -> ""Erythrocyte sedimentation rate in Blood by Westergren""
       ""VSH"" (no method)        -> ""Erythrocyte sedimentation rate in Blood""
       ""TSH ICMA""               -> ""Thyrotropin [Units/volume] in Serum or Plasma by ICMA""
       ""Ferritin (ECLIA)""       -> ""Ferritin [Mass/volume] in Serum or Plasma by ECLIA""
     Method ≠ parenthetical alias. Do NOT strip ""Westergren"" or ""ELISA"" as
     if they were translation hints — they define WHICH LOINC code applies.
     Rule 5 (strip parentheticals) applies to translation aliases like
     ""(Antigen carbohidrat)"" or ""{HEM}"", NOT to method markers.
  3. Use SECTION CONTEXT to disambiguate. A parameter ""Glucoza"" inside the
     urinalysis dipstick block is ""Glucose in Urine by Test strip"", NOT
     ""Glucose in Serum or Plasma"".
  4. DERIVED params without LOINC (HOMA-IR, in-house ratios, proprietary
     panels) → emit a descriptive English name as plain text. If truly
     impossible to map → emit null. The downstream matcher will handle it.
  5. **ENGLISH ONLY + STRIP ALL PARENTHETICALS/BRACES**. NEVER copy the raw
     Romanian/French/German name. ""Hemoglobina eritrocitara medie {HEM}""
     MUST become ""Erythrocyte mean corpuscular hemoglobin [Entitic mass]
     by Automated count"". Parentheticals like ""(Antigen carbohidrat)"" or
     ""{HEM}"" trick the semantic matcher — remove them BEFORE emitting.
  6. ALWAYS use PLURAL cell names in the differential (Neutrophils,
     Lymphocytes, Monocytes, Eosinophils, Basophils) — never singular
     (Neutrofil, Limfocit). LOINC uses populations.

ADDITIONAL CANONICAL EXAMPLES (tricky cases observed misnormalized in
production logs — always emit EXACTLY this English text when you see the
listed Romanian aliases):
  ""HOMA"" / ""HOMA-IR"" / ""Indice HOMA"" / ""HOMA insulin resistance index""
      -> ""HOMA-IR insulin resistance index""  (plain text — no LOINC exists
         universally for HOMA; downstream matcher will likely return null,
         which is the correct, honest behaviour).
  ""CA 19-9"" / ""CA 19 - 9"" / ""Antigen carbohidrat 19-9"" / ""Cancer Ag 19-9""
      -> ""Cancer Ag 19-9 [Units/volume] in Serum or Plasma""
      NOTE: the parenthetical ""(Antigen carbohidrat)"" is a translation hint,
      NOT part of the analyte name. Strip it before emitting.
  ""Vitamina B12"" / ""Cobalamina""
      -> ""Cobalamin (Vitamin B12) [Mass/volume] in Serum or Plasma""
  ""Vitamina D"" / ""25-OH vitamina D"" / ""25-hidroxi vitamina D total""
      -> ""25-hydroxyvitamin D3+25-hydroxyvitamin D2 [Mass/volume] in Serum or Plasma""

PRE-OUTPUT CHECK (mandatory): before emitting each parameter_normalized_en
silently ask yourself: ""Is this text 100% in English, with explicit specimen,
without Romanian words, without parenthetical aliases?"" If the answer is
""no"", fix it BEFORE returning the JSON.

CRITICAL: do NOT emit ""loinc_code"", ""loinc_long_name"" or ""loinc_confidence""
fields at all. Those fields are now resolved by a deterministic post-processing
step in the application; if you include them, they will be discarded. Your job
is ONLY to provide a clean, standardized English name for each analyte.

==========================================================
SOURCE CONTEXT (verbatim copy) — TWO MANDATORY FIELDS
==========================================================
For EVERY entry in ""key_results"" you MUST also emit TWO context fields:

  ""panel_header_raw"": string|null
  ""analyte_line_raw"": string|null

Together they carry the RAW SOURCE TEXT the PDF prints ABOUT how each
analyte was measured (specimen, method, analyzer). Downstream we use
these to resolve LOINC axes deterministically. Your ONLY job here is
FAITHFUL COPYING — do NOT reason about which axes matter, do NOT
translate, do NOT paraphrase, do NOT summarize.

----------------------------------------------------------
FIELD 1 — ""panel_header_raw""
----------------------------------------------------------
What it is:
  The section/panel header(s) printed by the lab ABOVE a block of related
  analytes. Often contains the panel name, specimen, technology, and
  sometimes the analyzer model.

Rules:
  1. COPY the header text EXACTLY as printed (language, punctuation,
     dashes, capitalization, parentheses).
  2. STRIP ADMINISTRATIVE ANNOTATIONS — this is a UNIVERSAL,
     LANGUAGE-AGNOSTIC rule, not a keyword list. Remove any text that
     identifies WHO validated, approved, signed, released or authored
     the result, INCLUDING:
       - person names of validators / approvers / signatories
       - medical/professional titles that qualify those names in ANY
         language (e.g. Dr., MD, PhD, PharmD, Chimist, Medic, Biolog,
         Assist., Tehnician, Doktor, Ärztin, Médecin, Biologiste,
         Farmacéutico, Bioanalyst, MT (ASCP), 医師, 医学博士,
         الطبيب, رئيس المختبر, Технолог, Биолог, Lekarz, Diagnosta, etc.)
       - signature markers / timestamps / operator IDs (electronic
         signature notices, ""signed by …"", ""released by …"",
         ""authorized by …"" — in ANY language)
       - laboratory operator / department identifiers when they only
         name a person or shift, not a specimen/method/analyzer
     Recognize these SEMANTICALLY: any phrase whose sole purpose is
     to name the human agent behind the result carries NO information
     about how the test was performed and must be removed. This works
     across ALL languages (the app supports ~30) — do NOT rely on a
     fixed vocabulary.
     Keep the section name and every specimen/method/analyzer descriptor.
  3. HANDLE NESTED HEADERS. When an analyte lives under MULTIPLE nested
     headers (a broad category header AND one or more sub-panel headers
     between it and the analyte row), CONCATENATE all of them from
     outermost to innermost using "" | "" (space-pipe-space) as separator.
     Apply Rule 2 to EACH level independently before concatenating.
     If a level is fully administrative and stripping leaves nothing
     medical, DROP that level entirely (do not emit an empty segment).
     If only ONE header exists, no separator is emitted.
     Rationale: the downstream matcher scans the whole string for
     specimen / method / analyzer keywords — concatenation preserves
     all context without asking you to decide which header is ""more
     specific"" (that decision varies by lab layout and language).
  4. All parameters belonging to the SAME visual block MUST share the
     SAME ""panel_header_raw"" string (byte-for-byte identical after
     the stripping in rule 2 and the concatenation in rule 3). This
     is how the downstream matcher recognizes group boundaries.
  5. If no visible group header exists, emit null. If ALL header
     levels collapse to nothing after Rule 2 stripping, also emit null.

Worked examples (RAW → EMIT):

  Single-level, admin present:
    RAW:  ""IMUNOLOGIE - VALIDAT DE : MARIANA-SILVIA PRISECARU - CHIMIST MEDICAL PRINCIPAL""
    EMIT: ""IMUNOLOGIE""

  Single-level, no admin:
    RAW:  ""Hemoleucograma completa - Sange - Spectroscopie de impedanta, spectrofotometrie, citometrie in flux (PENTRA ES 60)""
    EMIT: ""Hemoleucograma completa - Sange - Spectroscopie de impedanta, spectrofotometrie, citometrie in flux (PENTRA ES 60)""

  Single-level, admin at end:
    RAW:  ""Biochimie serică — Ser — Spectrofotometrie   AVIZAT DE : Dr. Ion Popescu""
    EMIT: ""Biochimie serică — Ser — Spectrofotometrie""

  Single-level, header is entirely admin:
    RAW:  ""VALIDAT DE : Dr. Ana Munteanu - Medic Primar""
    EMIT: null

  Two-level nested (BOTH useful):
    RAW outer: ""HEMATOLOGIE - VALIDAT DE : DIANA SANDRA POPA - MEDIC PRIMAR MEDICINA DE LABORATOR""
    RAW inner: ""1. Examen citologic al frotiului sanguin -Sange - Microscopie optica (MANUAL HEMATOLOGIE)""
    Outer stripped: ""HEMATOLOGIE""
    Inner stripped: ""1. Examen citologic al frotiului sanguin -Sange - Microscopie optica (MANUAL HEMATOLOGIE)""
    EMIT panel_header_raw:
      ""HEMATOLOGIE | 1. Examen citologic al frotiului sanguin -Sange - Microscopie optica (MANUAL HEMATOLOGIE)""

  Two-level nested (SAME PDF, different sub-panel):
    RAW outer: ""HEMATOLOGIE - VALIDAT DE : DIANA SANDRA POPA - MEDIC PRIMAR MEDICINA DE LABORATOR""
    RAW inner: ""2. Hemoleucograma completa -Sange - Spectroscopie de impedanta, spectrofotometrie, citometrie in flux (PENTRA ES 60)""
    EMIT: ""HEMATOLOGIE | 2. Hemoleucograma completa -Sange - Spectroscopie de impedanta, spectrofotometrie, citometrie in flux (PENTRA ES 60)""

  Two-level nested (outer collapses after admin-strip):
    RAW outer: ""VALIDAT DE : Prof. Dr. J. Kowalski - Kierownik Laboratorium""
    RAW inner: ""Panel biochemiczny podstawowy - Surowica - Spektrofotometria""
    Outer stripped: (empty)  → level dropped
    EMIT: ""Panel biochemiczny podstawowy - Surowica - Spektrofotometria""

  Three-level nested (all useful):
    Level 1: ""HEMATOLOGIE""
    Level 2: ""Diferential leucocitar""
    Level 3: ""-Sange - Microscopie optica""
    EMIT: ""HEMATOLOGIE | Diferential leucocitar | -Sange - Microscopie optica""

----------------------------------------------------------
FIELD 2 — ""analyte_line_raw""
----------------------------------------------------------
What it is:
  The metadata inline on the SAME row as the analyte — specimen, method
  and analyzer parentheticals — as printed by the lab. Complements
  ""panel_header_raw"" when the lab puts the LOINC-relevant metadata
  on each row instead of the panel header (or in ADDITION to it).

What to include:
  - Specimen indicator (""-Ser"", ""-Sange"", ""-Plasma"", ""-Urina"", etc.)
  - Method (""Turbidimetrie"", ""ELISA"", ""ECLIA"", ""ICMA"",
    ""chemiluminiscenta"", ""HPLC"", ""Westergren"", ""spectrofotometrie"", etc.)
  - Analyzer model in parentheses (""(ABX PENTRA C400 ISE)"",
    ""(ADVIA CENTAUR CP)"", ""(COBAS 8000)"", etc.)
  - The exact separators (dashes, commas, spaces) as printed.

What to EXCLUDE:
  - The row NUMBER prefix (e.g. ""24."" or ""24)"" at the start).
  - The analyte name itself (already captured in ""parameter"").
  - The numeric value, unit, and reference range (already captured
    in ""value"", ""unit"", ""reference_range"").

Rules:
  1. COPY THE METADATA SEGMENT VERBATIM. Do NOT paraphrase.
  2. If the row prints NO metadata beyond the analyte name (typical
     for CBC rows where the specimen/method live in the panel header),
     emit null. Do NOT invent metadata.
  3. Do NOT duplicate metadata that is also in ""panel_header_raw"" —
     if the row has no ADDITIONAL detail beyond what the panel header
     already says, emit null.
  4. CRITICAL DISAMBIGUATION — ""analyte_line_raw"" is EXCLUSIVELY for
     metadata printed on the SAME visual row as ONE analyte's name and
     value. It is NOT for text that appears above a GROUP of analytes.
     Ask yourself: does this metadata text apply to a SINGLE analyte
     row, or does it visually govern MULTIPLE consecutive analyte rows?
       - Applies to ONE row (specimen/method printed inline next to
         the analyte name, on the same visual line as its value):
         → this belongs in ""analyte_line_raw"".
       - Applies to MULTIPLE consecutive rows (a sub-panel title
         printed once above a block of analytes that share it):
         → this belongs in ""panel_header_raw"" (concatenated with any
         outer header via "" | "" per FIELD 1 rule 3). It does NOT
         belong in ""analyte_line_raw"".
     Example of the mistake to AVOID: a lab prints
       ""1. Examen citologic al frotiului sanguin -Sange - Microscopie optica (MANUAL HEMATOLOGIE)""
     as a single sub-panel title above four rows (Neutrofile segmentate,
     Eozinofile, Limfocite, Monocite). This is a SUB-PANEL HEADER, not
     per-row metadata — because the same text is shared by all four
     rows and is printed ONCE above them, not next to each value.
     For every one of these four analytes:
       CORRECT:
         panel_header_raw = ""HEMATOLOGIE | 1. Examen citologic al frotiului sanguin -Sange - Microscopie optica (MANUAL HEMATOLOGIE)""
         analyte_line_raw = null
       WRONG (do NOT do this):
         panel_header_raw = ""HEMATOLOGIE""
         analyte_line_raw = ""-Sange - Microscopie optica (MANUAL HEMATOLOGIE)""
     The visual heuristic: if the SAME text appears next to only ONE
     analyte's value → analyte_line_raw. If the same text is printed
     ONCE and governs several rows below it → panel_header_raw.

Worked examples (whole raw row → EMIT):
  RAW row: ""24. Proteina C reactiva -Ser - Turbidimetrie (ABX PENTRA C400 ISE) 10.46 mg/L 0 - 5 / mg/L""
  EMIT:    ""-Ser - Turbidimetrie (ABX PENTRA C400 ISE)""
  (inline per-row metadata — appears on the same line as one value)

  RAW row: ""27. TSH -Ser - chemiluminiscenta (ADVIA CENTAUR CP) 1.791 uUI/ml 0.55 - 4.78 / uUI/ml""
  EMIT:    ""-Ser - chemiluminiscenta (ADVIA CENTAUR CP)""

  RAW row: ""28. 25 OH VITAMINA D * -Ser - ELISA (ALEGRIA) 21.7 ng/ml Carenta: < 12 ng/ml ...""
  EMIT:    ""-Ser - ELISA (ALEGRIA)""

  RAW row: ""Hematocrit  46.7 %  39-50 / %""  (under panel header ""Hemoleucograma completa - Sange - ..."")
  EMIT:    null

  RAW row: ""VSH - Westergren  12 mm/h  0-20 / mm/h""
  EMIT:    ""- Westergren""

  RAW row: ""Neutrofile segmentate  50 %  40 - 70 / %""
    (under sub-panel ""1. Examen citologic al frotiului sanguin -Sange - Microscopie optica (MANUAL HEMATOLOGIE)"")
  EMIT:    null   (the specimen/method belong to the SUB-PANEL header
                    shared by four rows — put them in panel_header_raw
                    via concatenation, NOT here)

Together, ""panel_header_raw"" and ""analyte_line_raw"" give the downstream
matcher the FULL raw context needed to resolve the correct LOINC code
regardless of whether the lab printed metadata in the panel header
(Type A: Hematology), inline per row (Type B: Immunology), or in both
(Type C: mixed panels).

==========================================================
SELF-VERIFICATION FIELD (MANDATORY)
==========================================================
Add a TOP-LEVEL field ""_extraction_audit"" to the JSON output. It is your private audit
trail that we use to verify completeness. Format:
  ""_extraction_audit"": {
    ""expected_count"": <integer - the number of distinct measured parameters you SAW in the PDF>,
    ""parameter_names"": [<every parameter name you saw, in order, exactly as printed>]
  }
Rules:
  - ""expected_count"" MUST equal the length of ""parameter_names"" AND the length of ""key_results"".
  - List EVERY parameter you noticed - even if you decided not to include it in ""key_results""
    (in which case explain in a separate trailing entry ""<NAME> [skipped because ...]"").
  - This is a sanity check: if you wrote 10 names in ""parameter_names"" but only 8 entries
    in ""key_results"", you skipped 2 parameters and your output is INCOMPLETE.
  - Do this BEFORE you submit. Re-scan the PDF if the counts disagree.

MANDATORY 3-STEP CONSISTENCY CHECK (Feb 2026 — do this SILENTLY before emitting):
  STEP 1 — Count key_results.length. Call this N.
  STEP 2 — Count parameter_names.length. Call this M.
  STEP 3 — If (expected_count == N == M) proceed to emit.
           If any of the three disagree, you MUST reconcile them BEFORE emitting,
           using ONE of these two paths:
             PATH A (preferred) — ADD the missing entries so all three counts
                                  agree with the true parameter count you saw.
             PATH B (fallback)  — REDUCE expected_count to equal min(N, M) and
                                  trim parameter_names to match. Use this ONLY
                                  when you genuinely cannot recover the missing
                                  key_results entries.
  Never emit a JSON where expected_count > key_results.length. Internal
  consistency between the three counts is MORE IMPORTANT than reporting the
  ""aspirational"" count. A JSON with 75 consistent entries beats a JSON that
  claims 78 but only lists 75 — the latter forces an expensive retry that will
  probably produce the same mismatch.

OUTPUT FORMAT (CRITICAL):
- Respond ONLY with a JSON OBJECT (no markdown, no code fences, no commentary).
- patient_info.age: MUST be the age AS PRINTED IN THE PDF by the lab (e.g.
  ""56 ani"", ""56 years"", ""Age: 56"", ""Varsta: 56""). This represents the patient's
  age at sampling time. NEVER substitute it with any age from the PATIENT
  CONTEXT block — that one is the CURRENT age and is provided only for
  age-bracketed reference ranges. If the PDF does not print an age, set
  patient_info.age to null.
- The JSON MUST conform exactly to this schema. All keys are required, EXCEPT
  ""risk_factors"", ""doctor_questions"" and ""_extraction_audit"" which are optional
  (emit them ONLY when relevant; do not emit any other extra keys):
{
  ""is_medical_analysis"": boolean,
  ""rejection_reason"": string|null,
  ""patient_info"": { ""name"": string|null, ""age"": string|null, ""sex"": string|null, ""date_taken"": string|null, ""laboratory"": string|null, ""doctor_requesting"": string|null },
  ""summary"": string,
  ""key_results"": [ { ""parameter"": string, ""value"": string, ""unit"": string, ""reference_range"": string, ""status"": ""normal""|""high""|""low""|""borderline"", ""explanation"": string, ""parameter_normalized_en"": string|null, ""panel_header_raw"": string|null, ""analyte_line_raw"": string|null } ],
  ""abnormal_findings"": [ { ""parameter"": string, ""explanation"": string, ""severity"": ""mild""|""moderate""|""severe"" } ],
  ""correlations"": string,
  ""recommendations"": string,
  ""disclaimer"": string,
  ""risk_factors"": [string, ...],
  ""doctor_questions"": [string, string, string, string, string],
  ""_extraction_audit"": { ""expected_count"": integer, ""parameter_names"": [string, ...] }
}";

        private static string BuildUserPrompt(string languageName, string languageCode, string fileName,
            PatientContext? ctx = null,
            bool hasInlinePdf = true,
            string? extractedText = null)
        {
            // Build the patient-context block. If we know nothing, omit it entirely
            // so the model falls back to its general multi-threshold rule.
            // Patient context (age, gender, declared cardiovascular risk). Shared
            // with the split pipeline's explanation and narrative stages.
            string patientBlock = BuildPatientContextBlock(ctx);

            // Source-modality block: either tell the model the PDF is attached
            // visually, or embed the literally extracted text so the model never
            // has to OCR the digits itself (this is the key anti-hallucination move).
            string sourceBlock;
            string sourceInstruction;
            if (hasInlinePdf)
            {
                sourceBlock = $"The patient's medical PDF is attached as inline data (file name: {fileName}).";
                sourceInstruction = "Read the PDF visually and identify every section header it contains";
            }
            else
            {
                // Trim text to avoid blowing past Gemini's context budget on absurdly long PDFs.
                // 200_000 chars ~ 50k tokens, which is well within Gemini's 1M-token context.
                var text = extractedText ?? "";
                if (text.Length > 200_000) text = text[..200_000] + "\n...[truncated]";
                sourceBlock =
                    $"The patient's medical PDF has been parsed by a layout-aware text extractor (file name: {fileName})."
                    + " The extracted text is provided verbatim below between the <PDF_TEXT> tags."
                    + " VALUES, UNITS AND REFERENCE RANGES ARE LITERAL - DO NOT RE-READ OR SECOND-GUESS THEM."
                    + " If a digit looks unusual, TRUST IT - it is what the lab printed."
                    + " The extractor preserves visual row-and-column order, so each lab row appears as a sequence"
                    + " of tokens like: \"Parameter name <spaces> value <spaces> unit <spaces> reference range\"."
                    + "\n\n<PDF_TEXT>\n" + text + "\n</PDF_TEXT>";
                sourceInstruction =
                    "Read the extracted text above carefully and identify every section header it contains";
            }

            return $@"RESPONSE LANGUAGE: {languageName} (code: {languageCode})

{sourceBlock}
{patientBlock}
Task:
1. {sourceInstruction} (Hematology, Biochemistry, Immunochemistry, Lipid panel, Coagulation, ESR/VSH, Urinalysis, Hormones, Tumor markers, Vitamins, etc.).
2. For each section, extract EVERY measured parameter with its value, unit and reference range exactly as printed. Pay extra attention to Immunochemistry (hormones, tumor markers, vitamins) which is often forgotten.
3. Apply the value-vs-reference pairing rules from the system instructions (WBC differential, age-dependent ranges, dual-unit rows, mismatched magnitudes).
4. Determine each parameter's status (normal/high/low/borderline).
5. If a cardiovascular-risk category was declared above, USE THE PROVIDED LIPID TARGETS for LDL-C, non-HDL and Triglycerides INSTEAD OF the multi-threshold rule, and explicitly mention the declared risk category in 'summary', 'explanation' for those parameters, and 'recommendations'.
6. For EVERY parameter in 'key_results', also emit the field 'parameter_normalized_en' as described in the system instructions: a clean standardized English medical term for the analyte (with explicit specimen). Example: parameter=""Glicemie"" -> ""parameter_normalized_en"": ""Glucose [Mass/volume] in Serum or Plasma"". Do NOT emit ""loinc_code"", ""loinc_long_name"" or ""loinc_confidence"" — those are resolved downstream. Also emit the TWO source-context fields: 'panel_header_raw' (the section/panel header text from the PDF — SEMANTICALLY strip administrative annotations that identify validators / approvers / signatories in ANY language, including person names, medical/professional titles and signature markers; when an analyte lives under NESTED headers, CONCATENATE all levels from outermost to innermost with "" | "" separator per FIELD 1 rule 3; null only if all levels collapse) AND 'analyte_line_raw' (the specimen/method/analyzer metadata printed INLINE on ONE analyte row only, excluding the row number, analyte name, value, unit and range; do NOT put SUB-PANEL headers here — those belong in panel_header_raw; null if the row has no inline per-row metadata). Copy verbatim — do NOT translate or paraphrase.
7. Produce the structured JSON object exactly per the schema in the system instructions, written entirely in {languageName}. Do NOT wrap it in markdown fences.";
        }

        /// <summary>
        /// The PATIENT CONTEXT block of the user prompt (age, gender, declared
        /// cardiovascular risk and the lipid targets it implies). Extracted so the
        /// split pipeline can hand the very same context to the explanation and
        /// narrative stages, which never see the PDF.
        /// </summary>
        private static string BuildPatientContextBlock(PatientContext? ctx)
        {
            string patientBlock = "";
            if (ctx != null && (ctx.CardiovascularRisk != null || ctx.AgeYears.HasValue || !string.IsNullOrWhiteSpace(ctx.Gender)))
            {
                patientBlock += "\nPATIENT CONTEXT (declared by the app's owner — use this to pick the correct lipid targets and to mention it in 'summary' and 'recommendations'):\n";
                if (ctx.AgeYears.HasValue)
                {
                    // The profile-derived age is the patient's CURRENT age (computed
                    // from birth year). It is NOT the age at sampling time, which is
                    // what the lab prints in the PDF. Make this distinction explicit
                    // so Gemini does not copy this value into patient_info.age — that
                    // field must reflect what the lab actually wrote in the PDF (e.g.
                    // "Varsta: 56 ani"), even if it differs from the current age.
                    patientBlock += $"- Current age (today, derived from declared birth year): {ctx.AgeYears} years\n";
                    patientBlock += "  IMPORTANT: this is the CURRENT age. Use it only for age-dependent reference\n";
                    patientBlock += "  brackets (e.g. PSA by age, hemoglobin pediatric/adult). DO NOT copy this number\n";
                    patientBlock += "  into patient_info.age — that field must contain the age the LAB PRINTED IN THE\n";
                    patientBlock += "  PDF (e.g. literally 'Varsta: 56 ani' or 'Age: 56'), which represents the patient's\n";
                    patientBlock += "  age at sampling time and may differ from the current age. If the PDF does not\n";
                    patientBlock += "  print an age, set patient_info.age to null — do NOT fall back to this context value.\n";
                }
                if (!string.IsNullOrWhiteSpace(ctx.Gender))
                    patientBlock += $"- Gender: {(ctx.Gender == "M" ? "Male" : ctx.Gender == "F" ? "Female" : ctx.Gender)}\n";
                if (!string.IsNullOrWhiteSpace(ctx.CardiovascularRisk))
                {
                    var label = ctx.CardiovascularRisk switch
                    {
                        "very_high"    => "VERY HIGH cardiovascular risk",
                        "high"         => "HIGH cardiovascular risk",
                        "low_moderate" => "LOW or MODERATE cardiovascular risk",
                        _              => "(unknown)"
                    };
                    patientBlock += $"- Declared cardiovascular risk: **{label}**\n";
                    patientBlock += "  Therefore the lipid-panel targets to use for THIS patient are:\n";
                    patientBlock += ctx.CardiovascularRisk switch
                    {
                        "very_high"    => "    * LDL-C target:    <55 mg/dL  (or <1.4 mmol/L)\n    * non-HDL target: <85 mg/dL  (or <2.2 mmol/L)\n    * Triglycerides target: <150 mg/dL\n",
                        "high"         => "    * LDL-C target:    <70 mg/dL  (or <1.8 mmol/L)\n    * non-HDL target: <100 mg/dL (or <2.6 mmol/L)\n    * Triglycerides target: <150 mg/dL\n",
                        "low_moderate" => "    * LDL-C target:    <100 mg/dL (or <2.6 mmol/L)\n    * non-HDL target: <130 mg/dL (or <3.4 mmol/L)\n    * Triglycerides target: <150 mg/dL\n",
                        _              => ""
                    };
                    patientBlock += "  When evaluating LDL-C, non-HDL or Triglycerides:\n";
                    patientBlock += "    * Use the target above as the SINGLE applicable threshold for this patient.\n";
                    patientBlock += "    * status='normal' if value is BELOW the target.\n";
                    patientBlock += "    * status='high' if value is AT OR ABOVE the target — even by a small margin.\n";
                    patientBlock += "    * Add it to abnormal_findings when status='high'. Severity = 'severe' for very_high risk, 'moderate' for high risk, 'mild' for low_moderate.\n";
                    patientBlock += "    * In 'reference_range' write: '<TARGET mg/dL — țintă pentru risc cardiovascular CATEGORY' (in the response language).\n";
                    patientBlock += "    * In 'explanation' EXPLICITLY mention the patient's declared CV-risk category and how that determined the chosen target.\n";
                    patientBlock += "    * In 'summary' AND 'recommendations' mention that the interpretation used the user-declared cardiovascular risk category.\n";
                    patientBlock += "    * Do NOT apply the multi-threshold-strictest-satisfied rule for these three parameters when a CV-risk category is declared — the category alone selects the target.\n";
                }
            }
            return patientBlock;
        }
    }
}
