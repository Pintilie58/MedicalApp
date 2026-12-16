using MedicalApp.Data;
using MedicalApp.Models;
using MedicalApp.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;

namespace MedicalApp.Areas.CAM.Controllers
{
    /// <summary>
    /// Listă pacienți pentru o clinică (CAM). Faza 2: căutare + tabel
    /// simplu. Faza 3 va adăuga și istoricul analizelor per pacient.
    /// </summary>
    [Area("CAM")]
    public class PatientsController : Controller
    {
        private readonly AppDbContext _db;
        private readonly ILogger<PatientsController> _logger;

        public PatientsController(AppDbContext db, ILogger<PatientsController> logger)
        {
            _db = db;
            _logger = logger;
        }

        private string? CurrentEmail => HttpContext.Session.GetString("UserEmail");

        [HttpGet]
        public async Task<IActionResult> Index(string? q)
        {
            if (string.IsNullOrEmpty(CurrentEmail))
                return RedirectToAction("Index", "Home", new { area = "" });

            var clinic = await _db.Clinics.AsNoTracking()
                .FirstOrDefaultAsync(c => c.UserEmail == CurrentEmail);
            if (clinic == null)
            {
                return RedirectToAction("Index", "Dashboard", new { area = "CAM" });
            }

            var query = _db.ClinicPatients.AsNoTracking()
                .Where(p => p.ClinicId == clinic.Id);

            if (!string.IsNullOrWhiteSpace(q))
            {
                // Search on normalized key (covers diacritics + word order)
                // OR on email substring. Both case-insensitive on SQL Server.
                var qNorm = CamPatientKey.Normalize(q);
                var qLower = q.Trim().ToLowerInvariant();
                query = query.Where(p =>
                    p.NameKey.Contains(qNorm) ||
                    p.Email.ToLower().Contains(qLower));
            }

            var rows = await query
                .OrderBy(p => p.Name)
                .Take(500)
                .ToListAsync();

            // Count analyses per patient — single round-trip.
            var patientIds = rows.Select(p => p.Id).ToList();
            var counts = await _db.ClinicAnalyses.AsNoTracking()
                .Where(a => patientIds.Contains(a.PatientId))
                .GroupBy(a => a.PatientId)
                .Select(g => new { Pid = g.Key, Cnt = g.Count() })
                .ToDictionaryAsync(x => x.Pid, x => x.Cnt);

            var vm = new Models.CamPatientsListViewModel
            {
                ClinicName = clinic.Name,
                Query = q ?? string.Empty,
                Items = rows.Select(p => new Models.CamPatientsListViewModel.Row
                {
                    Id = p.Id,
                    Name = p.Name,
                    Email = p.Email,
                    CreatedAt = p.CreatedAt,
                    AnalysesCount = counts.TryGetValue(p.Id, out var c) ? c : 0
                }).ToList()
            };

            return View(vm);
        }

        // ----- POST: șterge pacient + toate analizele asociate -----
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> Delete(int id)
        {
            if (string.IsNullOrEmpty(CurrentEmail))
                return RedirectToAction("Index", "Home", new { area = "" });

            var clinic = await _db.Clinics.FirstOrDefaultAsync(c => c.UserEmail == CurrentEmail);
            if (clinic == null)
                return RedirectToAction("Index", "Dashboard", new { area = "CAM" });

            // Scope by ClinicId to prevent cross-clinic deletion.
            var patient = await _db.ClinicPatients
                .FirstOrDefaultAsync(p => p.Id == id && p.ClinicId == clinic.Id);
            if (patient == null)
            {
                TempData["ErrorMessage"] = Loc.T("ErrPatientNotFound");
                return RedirectToAction(nameof(Index));
            }

            // Remove all analyses tied to this patient first (FK chain).
            var analyses = await _db.ClinicAnalyses
                .Where(a => a.PatientId == patient.Id)
                .ToListAsync();
            if (analyses.Count > 0)
            {
                _db.ClinicAnalyses.RemoveRange(analyses);
            }

            _db.ClinicPatients.Remove(patient);
            await _db.SaveChangesAsync();

            TempData["SuccessMessage"] = string.Format(
                Loc.T("OkPatientDeleted"), patient.Name, analyses.Count);
            return RedirectToAction(nameof(Index));
        }
            // ----- "Analize" window: one patient's analyses (this clinic only) -----
        private async Task<(Clinic? clinic, ClinicPatient? patient)> OwnPatientAsync(int id)
        {
            if (string.IsNullOrEmpty(CurrentEmail)) return (null, null);
            var clinic = await _db.Clinics.AsNoTracking().FirstOrDefaultAsync(c => c.UserEmail == CurrentEmail);
            if (clinic == null) return (null, null);
            var patient = await _db.ClinicPatients.AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == id && p.ClinicId == clinic.Id);
            return (clinic, patient);
        }

        private Task<List<ClinicAnalysis>> SelectedAsync(Clinic clinic, ClinicPatient patient, int[] ids) =>
            _db.ClinicAnalyses.Where(a => a.ClinicId == clinic.Id && a.PatientId == patient.Id && ids.Contains(a.Id))
                .ToListAsync();

        [HttpGet]
        public async Task<IActionResult> Analyses(int id)
        {
            var (clinic, patient) = await OwnPatientAsync(id);
            if (clinic == null) return Unauthorized();
            if (patient == null) return NotFound();
            var items = await _db.ClinicAnalyses.AsNoTracking()
                .Where(a => a.ClinicId == clinic.Id && a.PatientId == patient.Id)
                .OrderByDescending(a => a.SamplingDate ?? a.ProcessedAt)
                .Select(a => new { id = a.Id, file = a.OriginalFileName, sampling = a.SamplingDate, processed = a.ProcessedAt })
                .ToListAsync();
            return Json(new
            {
                name = patient.Name,
                email = patient.Email,
                items = items.Select(a => new
                {
                    a.id, a.file,
                    sampling = a.sampling?.ToString("dd.MM.yyyy"),
                    processed = a.processed.ToLocalTime().ToString("dd.MM.yyyy HH:mm")
                })
            });
        }

        // Re-sends the saved interpretations (no AI call, no credits) in ONE e-mail to the patient.
        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> ResendAnalyses(int id, int[] ids,
            [FromServices] PdfReportGenerator pdfGen, [FromServices] CamComparePdfGenerator compareGen,
            [FromServices] IEmailService email)
        {
            var (clinic, patient) = await OwnPatientAsync(id);
            if (clinic == null) return Unauthorized();
            if (patient == null) return NotFound();
            var selected = await SelectedAsync(clinic, patient, ids ?? Array.Empty<int>());
            if (selected.Count == 0) return BadRequest(new { ok = false, error = Loc.T("ErrNoFileSelected") });

            try
            {
                var opts = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };
                var attachments = new List<(byte[] Bytes, string FileName, string MimeType)>();
                var names = new List<string>();
                foreach (var a in selected.OrderBy(a => a.SamplingDate ?? a.ProcessedAt))
                {
                    if (string.IsNullOrWhiteSpace(a.RawJsonResult)) continue;
                    var result = JsonSerializer.Deserialize<InterpretationResult>(a.RawJsonResult, opts);
                    if (result == null) continue;
                    var baseName = string.Concat(Path.GetFileNameWithoutExtension(a.OriginalFileName)
                        .Select(ch => Path.GetInvalidFileNameChars().Contains(ch) ? '_' : ch));
                    var fileName = $"Interpretare_{baseName}.pdf";
                    if (attachments.Any(x => x.FileName == fileName)) fileName = $"Interpretare_{baseName}_{a.Id}.pdf";
                    attachments.Add((pdfGen.Generate(result, LocalizedLabels.ForCurrentUi()), fileName, "application/pdf"));
                    names.Add(fileName);
                }
                if (attachments.Count == 0) return BadRequest(new { ok = false, error = Loc.T("CamPaNothingToSend") });

                var compare = selected.Count >= 2 ? compareGen.GenerateIfPossible(clinic, patient, selected) : null;
                if (compare != null) attachments.Add((compare, "Raport_Comparatie.pdf", "application/pdf"));

                var line = string.Format(Loc.T("CamEmailResendLine"), attachments.Count,
                    string.Join(", ", names.Select(n => "<em>" + System.Net.WebUtility.HtmlEncode(n) + "</em>")))
                    + (compare != null ? Loc.T("CamEmailResendCompare") : "") + ".";
                var html = CamPatientEmailBuilder.BuildHtml(clinic, patient, true, compare != null, null, line);
                await email.SendEmailWithAttachmentsAsync(patient.Email, CamPatientEmailBuilder.BuildSubject(clinic), html, attachments);
                _logger.LogInformation("CAM resend: clinic {Clinic} patient {Patient} — {Count} interpretations, compare={Compare}",
                    clinic.Id, patient.Id, names.Count, compare != null);
                return Json(new
                {
                    ok = true,
                    message = string.Format(Loc.T("CamPaSent"), patient.Email, names.Count) + (compare != null ? Loc.T("CamPaSentCompare") : "") + "."
                });
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "CAM resend failed for patient {Patient}", patient.Id);
                return StatusCode(500, new { ok = false, error = string.Format(Loc.T("CamPaError"), ex.Message) });
            }
        }

        [HttpPost]
        [ValidateAntiForgeryToken]
        public async Task<IActionResult> DeleteAnalyses(int id, int[] ids)
        {
            var (clinic, patient) = await OwnPatientAsync(id);
            if (clinic == null) return Unauthorized();
            if (patient == null) return NotFound();
            var selected = await SelectedAsync(clinic, patient, ids ?? Array.Empty<int>());
            if (selected.Count == 0) return BadRequest(new { ok = false, error = Loc.T("ErrNoFileSelected") });
            _db.ClinicAnalyses.RemoveRange(selected);
            await _db.SaveChangesAsync();
            return Json(new { ok = true, message = string.Format(Loc.T("CamPaDeleted"), selected.Count) });
        }
}
}
