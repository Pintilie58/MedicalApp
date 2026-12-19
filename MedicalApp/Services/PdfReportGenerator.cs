using MedicalApp.Models;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using System.Text.RegularExpressions;

namespace MedicalApp.Services
{
    /// <summary>
    /// Generates the A4 PDF report from an InterpretationResult.
    /// Layout rules: horizontal separator lines only (no boxes), clean vertical alignment,
    /// branded header/footer with www.mymedicalapp.net and tagline.
    /// </summary>
    public class PdfReportGenerator
    {
        private const string BrandColor = "#0d47a1";   // deep blue
        private const string AccentRed = "#c62828";   // high values
        private const string AccentBlue = "#1565c0";  // low values
        private const string AccentGreen = "#2e7d32"; // normal
        private const string AccentYellow = "#f9a825";// borderline
        private const string MutedText = "#6c757d";

        // Freemium blur palette — kept here so the blur visually reads as a single
        // "redacted" effect across the whole report.
        private const string BlurBlockColor = "#dadce0";   // text replaced by gray bars
        private const string BlurRowBackground = "#f5f6f7"; // subtle background tint
        private const string WatermarkColor = "#eef0f2";   // very light gray "DEMO"

        // Freemium call-to-action: clickable "unlock for FREE" buttons inside the PDF.
        private const string CtaOrange = "#e65100";

        /// <summary>
        /// Target of the in-PDF "unlock for FREE" buttons. Set once at startup from
        /// configuration ("PdfCta:BuyCreditsUrl") — points at localhost while testing,
        /// at the public domain after hosting. No rebuild of this file needed.
        /// </summary>
        public static string BuyCreditsUrl { get; set; } = "https://localhost:5001/Account/Dashboard";

        static PdfReportGenerator()
        {
            // QuestPDF Community license is free for personal use and companies
            // with annual revenue under 1M USD. Replace if/when moving to a paid tier.
            QuestPDF.Settings.License = LicenseType.Community;
        }

        /// <summary>Legacy entry point — generates an unblurred (paid) report.</summary>
        public byte[] Generate(InterpretationResult result, LocalizedLabels labels)
            => Generate(result, labels, isFreemium: false);

        /// <summary>
        /// Generates the PDF. When <paramref name="isFreemium"/> is true, ~60% of the
        /// data-heavy sections (results table, abnormal findings, correlations,
        /// recommendations, risk factors) are replaced with redacted gray blocks
        /// and a large "DEMO" watermark is painted across every page.
        /// The summary stays visible so the user can taste the value before paying.
        /// </summary>
        public byte[] Generate(InterpretationResult result, LocalizedLabels labels, bool isFreemium)
        {
            return Document.Create(container =>
            {
                container.Page(page =>
                {
                    page.Size(PageSizes.A4);
                    page.Margin(2, Unit.Centimetre);
                    page.PageColor(Colors.White);
                    page.DefaultTextStyle(x => x.FontSize(10).FontColor(Colors.Black).FontFamily(PdfBranding.FontChain));

                    if (isFreemium)
                    {
                        // Big light "DEMO" diagonal-ish watermark behind every page.
                        // We use AlignCenter+Middle for a centered banner; QuestPDF
                        // doesn't expose arbitrary-angle rotation in a portable way,
                        // so we ship with a horizontal large-font version which is
                        // perfectly readable and works on all renderers.
                        page.Background().AlignCenter().AlignMiddle()
                            .Text(labels.FreemiumWatermarkText)
                            .FontSize(140).Bold().FontColor(WatermarkColor);
                    }

                    page.Header().Element(h => ComposeHeader(h, labels));
                    page.Content().Element(c => ComposeContent(c, result, labels, isFreemium));
                    page.Footer().Element(f => ComposeFooter(f, labels));
                });
            }).GeneratePdf();
        }

        // -------------------- Header --------------------
        private static void ComposeHeader(IContainer container, LocalizedLabels labels)
        {
            container.Column(col =>
            {
                col.Spacing(2);

                col.Item().AlignCenter().Text(labels.BrandTitle)
                    .FontSize(20).Bold().FontColor(BrandColor);

                col.Item().AlignCenter().Text(labels.BrandSubtitle)
                    .FontSize(10).FontColor(MutedText);

                col.Item().AlignCenter().Text("www.mymedicalapp.net")
                    .FontSize(9).FontColor(BrandColor);

                col.Item().PaddingVertical(6).LineHorizontal(1).LineColor(BrandColor);
            });
        }

        // -------------------- Content --------------------
        private static void ComposeContent(IContainer container, InterpretationResult r, LocalizedLabels labels, bool isFreemium)
        {
            container.PaddingVertical(10).Column(col =>
            {
                col.Spacing(14);

                // Freemium banner — sits right at the top so the user can never
                // miss why parts of the report are redacted.
                if (isFreemium)
                {
                    col.Item().Background("#FFF8E1").BorderLeft(4).BorderColor("#F9A825")
                        .Padding(10).Column(b =>
                        {
                            b.Item().Text(labels.FreemiumBannerTitle)
                                .FontSize(11).Bold().FontColor("#7A5700");
                            b.Item().PaddingTop(2).Text(labels.FreemiumBannerBody)
                                .FontSize(9).FontColor("#7A5700");
                            b.Item().PaddingTop(6).Text(t =>
                            {
                                t.Span(labels.FreemiumAttentionWord + " ")
                                    .FontSize(11).Bold().FontColor(AccentRed);
                                t.Span("- ").FontSize(10).FontColor("#7A5700");
                                AppendHighlighted(t, labels.FreemiumAttentionLine,
                                    labels.FreemiumFreeWord, 10, "#7A5700");
                            });
                        });

                    col.Item().Element(e => UnlockButton(e, labels));
                }

                // Opening tagline
                col.Item().AlignCenter().Text(labels.Tagline)
                    .FontSize(11).Italic().FontColor(BrandColor);

                // Patient info — never blurred (the user already has this info)
                if (r.PatientInfo != null)
                {
                    col.Item().Element(e => Section(e, labels.PatientInfo));
                    col.Item().Element(e => PatientInfoTable(e, r.PatientInfo, labels));
                }

                // Biological age (PhenoAge) — first block of the interpretation.
                if (r.BiologicalAge != null)
                {
                    var (bioHead, bioImpacts, bioNotes) = PhenoAgeCalculator.Describe(r.BiologicalAge, null);
                    col.Item().Element(e => Section(e, Loc.T("BioAgeTitle")));
                    col.Item().Background("#EEF4EF").Border(1).BorderColor("#7A9180").Padding(8).Column(bc =>
                    {
                        bc.Spacing(3);
                        if (bioHead != null) bc.Item().Text(bioHead).FontSize(11).Bold().FontColor("#2E4A37");
                        var promo = PhenoAgeCalculator.Promo(r.BiologicalAge, null);
                        if (promo != null)
                        {
                            bc.Item().Text(promo.Title).FontSize(13).Bold().FontColor("#2E4A37");
                            bc.Item().Text(promo.Lead).FontSize(10).Bold();
                            bc.Item().PaddingTop(3).Background("#F4F8F5").Border(0.5f).BorderColor("#C9D6CC").Padding(6).Column(cc =>
                            {
                                cc.Spacing(3);
                                cc.Item().Text($"{promo.Have}  ({promo.PresentCount}/9)").FontSize(9.5f).Bold().FontColor("#2E4A37");
                                cc.Item().Table(t =>
                                {
                                    t.ColumnsDefinition(c => { c.RelativeColumn(); c.RelativeColumn(); c.RelativeColumn(); });
                                    foreach (var ch in promo.Checklist)
                                        t.Cell().Padding(2).Row(row =>
                                        {
                                            row.ConstantItem(11).PaddingTop(2.5f).Width(7).Height(7).Background(ch.Present ? "#2E7D4F" : "#FFFFFF").Border(1).BorderColor(ch.Present ? "#2E7D4F" : "#C77700");
                                            row.RelativeItem().Text(t2 =>
                                            {
                                                t2.Span(ch.Name).FontSize(8.5f).Bold();
                                                t2.Span($"  {(ch.Present ? promo.PresentLbl : promo.MissingLbl)}").FontSize(7).FontColor(ch.Present ? "#2E7D4F" : "#C77700");
                                            });
                                        });
                                });
                            });
                            bc.Item().PaddingTop(3).Text(promo.Need).FontSize(10).Bold().FontColor("#C77700");
                            bc.Item().Text(promo.Add).FontSize(10).Bold();
                            bc.Item().Hyperlink(PhenoAgeCalculator.PublicSite + promo.LabPath).Text("► " + promo.LabButton).FontSize(9.5f).Bold().Underline().FontColor("#2E7D4F");
                            if (promo.RdwNote != null) bc.Item().Text(promo.RdwNote).FontSize(8.5f).Italic().FontColor("#455A4C");
                            bc.Item().PaddingTop(3).Text(promo.P1).FontSize(9.5f);
                            bc.Item().Text(promo.P2).FontSize(9.5f);
                            bc.Item().Text(promo.P3).FontSize(9.5f);
                            foreach (var bl in promo.Bullets)
                                bc.Item().PaddingLeft(8).Row(row => { row.ConstantItem(9).Text("•").FontSize(9.5f); row.RelativeItem().Text(bl).FontSize(9.5f); });
                            bc.Item().PaddingTop(4).Background("#E3F1E7").Padding(5).AlignCenter().Text(promo.Motto).FontSize(10).Bold().FontColor("#2E4A37");
                            bc.Item().PaddingTop(3).Text(promo.Small1).FontSize(6.5f).FontColor("#7A8A80");
                            bc.Item().Text(promo.Small2).FontSize(6.5f).FontColor("#7A8A80");
                            bc.Item().Text(promo.Disclaimer).FontSize(9).Italic().FontColor("#455A4C");
                        }
                        var ins = PhenoAgeCalculator.Insights(r.BiologicalAge, null);
                        var insColor = ins != null && ins.Younger ? "#2E7D4F" : "#C77700";
                        if (ins != null)
                        {
                            bc.Item().Background(ins.Younger ? "#E3F1E7" : "#FFF1DC").PaddingVertical(4).PaddingHorizontal(6)
                                .Text(ins.Encouragement).FontSize(10).Bold().FontColor(insColor);
                            var (mn, mx) = PhenoAgeCalculator.BandScale(ins.Chrono, ins.Bio);
                            double lo = Math.Min(ins.Chrono, ins.Bio), hi = Math.Max(ins.Chrono, ins.Bio);
                            float L = (float)Math.Max(lo - mn, 0.01), W = (float)Math.Max(hi - lo, 0.3), R = (float)Math.Max(mx - hi, 0.01);
                            bc.Item().PaddingTop(4).Height(7).Row(row =>
                            {
                                row.RelativeItem(L).Background("#D9E1DB");
                                row.RelativeItem(W).Background(insColor);
                                row.RelativeItem(R).Background("#D9E1DB");
                            });
                            var ciP = System.Globalization.CultureInfo.CurrentUICulture;
                            string bioLbl = $"{Loc.T("BioAgeBio")}: {ins.Bio.ToString("0.0", ciP)}", chrLbl = $"{Loc.T("BioAgeChrono")}: {ins.Chrono.ToString("0.#", ciP)}";
                            bc.Item().Row(row =>
                            {
                                row.ConstantItem(18).Text(mn.ToString("0")).FontSize(7).FontColor("#7A9180");
                                row.RelativeItem().Text(t =>
                                {
                                    t.AlignCenter();
                                    t.Span((ins.Younger ? bioLbl : chrLbl) + "     |     ").FontSize(8).FontColor(ins.Younger ? insColor : "#455A4C").Bold();
                                    t.Span(ins.Younger ? chrLbl : bioLbl).FontSize(8).FontColor(ins.Younger ? "#455A4C" : insColor).Bold();
                                });
                                row.ConstantItem(18).AlignRight().Text(mx.ToString("0")).FontSize(7).FontColor("#7A9180");
                            });
                        }
                        var bt = PhenoAgeCalculator.ImpactTable(r.BiologicalAge, null);
                        if (bt != null)
                        {
                            bc.Item().PaddingTop(3).Text(Loc.T("BioAgeImpactTitle")).FontSize(9).Bold().FontColor("#2E4A37");
                            bc.Item().Table(t =>
                            {
                                t.ColumnsDefinition(c => { c.RelativeColumn(4); c.RelativeColumn(2); c.RelativeColumn(2); c.RelativeColumn(1.2f); });
                                foreach (var h in bt.Value.header)
                                    t.Cell().BorderBottom(1).BorderColor("#7A9180").PaddingVertical(2).Text(h).FontSize(8.5f).Bold();
                                for (int i = 0; i < bt.Value.rows.Count; i++)
                                {
                                    bool last = i == bt.Value.rows.Count - 1, refRow = i == bt.Value.rows.Count - 2;
                                    foreach (var cell in bt.Value.rows[i])
                                    {
                                        var tx = t.Cell().BorderBottom(0.5f).BorderColor("#C9D6CC").PaddingVertical(1.5f).Text(cell).FontSize(8.5f);
                                        if (last) tx.Bold(); else if (refRow) tx.Italic();
                                    }
                                }
                            });
                            bc.Item().Text(bt.Value.note).FontSize(8).FontColor("#455A4C");
                        }
                        if (ins != null)
                        {
                            void Items(string title, List<PhenoAgeCalculator.InsightItem> items, string color)
                            {
                                if (items.Count == 0) return;
                                bc.Item().PaddingTop(5).Text(title).FontSize(9.5f).Bold().FontColor("#2E4A37");
                                foreach (var it in items)
                                    bc.Item().PaddingTop(2).Row(row =>
                                    {
                                        row.ConstantItem(12).PaddingTop(3).Width(7).Height(7).Background(color);
                                        row.RelativeItem().Column(ic =>
                                        {
                                            ic.Item().Text(t => { t.Span(it.Title).FontSize(9).Bold(); t.Span("  " + it.Years).FontSize(8.5f).FontColor(color).Bold(); });
                                            ic.Item().Text(it.Text).FontSize(8.5f);
                                            if (it.Gain != null) ic.Item().Text(it.Gain).FontSize(8.5f).Italic().FontColor("#2E7D4F");
                                        });
                                    });
                            }
                            Items(ins.FavTitle, ins.Favorable, "#2E7D4F");
                            Items(ins.AttTitle, ins.Attention, "#C77700");
                            if (ins.Attention.Count > 0) bc.Item().PaddingTop(2).Text(ins.AttNote).FontSize(8).Italic().FontColor("#6B7B70");
                        }
                        foreach (var n in bioNotes) bc.Item().Text(n).FontSize(9).Italic().FontColor("#455A4C");
                        if (ins != null) bc.Item().PaddingTop(4).Text(PhenoAgeTexts.T("about", System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName)).FontSize(6.5f).FontColor("#7A8A80");
                    });
                }

                // Summary — never blurred (teaser to lure the upgrade)
                if (!string.IsNullOrWhiteSpace(r.Summary))
                {
                    col.Item().Element(e => Section(e, labels.Summary));
                    col.Item().Element(e => SentenceList(e, r.Summary!));
                }

                // Risk Factors — list, intercalated blur in freemium
                if (r.RiskFactors != null && r.RiskFactors.Count > 0)
                {
                    col.Item().Element(e => Section(e, labels.RiskFactors));
                    var visibleRisks = r.RiskFactors.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
                    for (int i = 0; i < visibleRisks.Count; i++)
                    {
                        var rf = visibleRisks[i];
                        bool blur = isFreemium && BlurAt(i);
                        col.Item().PaddingBottom(3).Row(row =>
                        {
                            row.AutoItem().PaddingRight(6).Text("⚠")
                                .FontColor(blur ? BlurBlockColor : AccentYellow).Bold().FontSize(11);
                            if (blur)
                                row.RelativeItem().Element(e => BlurifyTextBlock(e, rf, labels));
                            else
                                row.RelativeItem().Text(rf).FontSize(10);
                        });
                    }
                    // Mandatory short medical disclaimer right below the list.
                    col.Item().PaddingTop(2).Background("#FFF7E6")
                        .Padding(8).Text(labels.RiskFactorsDisclaimer)
                        .FontSize(8).Italic().FontColor(MutedText);
                }

                // Key results table — most data-heavy section, prime blur target
                if (r.KeyResults != null && r.KeyResults.Count > 0)
                {
                    col.Item().Element(e => Section(e, labels.KeyResults));
                    col.Item().Element(e => KeyResultsTable(e, r.KeyResults, labels, isFreemium));
                    if (isFreemium)
                        col.Item().Element(e => UnlockButton(e, labels));
                }

                // Abnormal findings — list, intercalated blur in freemium
                if (r.AbnormalFindings != null && r.AbnormalFindings.Count > 0)
                {
                    col.Item().Element(e => Section(e, labels.AbnormalFindings));
                    for (int i = 0; i < r.AbnormalFindings.Count; i++)
                    {
                        var f = r.AbnormalFindings[i];
                        bool blur = isFreemium && BlurAt(i);
                        // Match the analyte so the block can be colored by the
                        // VALUE (red/blue/mustard) and print value + unit.
                        var src = AbnormalFindingsCompleter.FindKeyResult(r, f.Parameter);
                        col.Item().Element(e => AbnormalFindingBlock(e, f, src, blur, labels));
                    }
                }

                // Correlations — sentence-level intercalated blur
                if (!string.IsNullOrWhiteSpace(r.Correlations))
                {
                    col.Item().Element(e => Section(e, labels.Correlations));
                    if (isFreemium)
                        col.Item().Element(e => BlurifySentenceText(e, r.Correlations!, labels));
                    else
                        col.Item().Element(e => SentenceList(e, r.Correlations!));
                }

                // Recommendations — sentence-level intercalated blur
                if (!string.IsNullOrWhiteSpace(r.Recommendations))
                {
                    col.Item().Element(e => Section(e, labels.Recommendations));
                    if (isFreemium)
                        col.Item().Element(e => BlurifySentenceText(e, r.Recommendations!, labels));
                    else
                        col.Item().Element(e => SentenceList(e, r.Recommendations!));
                }

                // Doctor Questions — numbered list 1..N, intercalated blur in freemium.
                // Mirrors the Risk Factors pattern: graceful if null/empty (older
                // interpretations in the DB simply don't render this section).
                if (r.DoctorQuestions != null && r.DoctorQuestions.Count > 0)
                {
                    col.Item().Element(e => Section(e, labels.DoctorQuestions));
                    var visibleQuestions = r.DoctorQuestions
                        .Where(x => !string.IsNullOrWhiteSpace(x))
                        .ToList();
                    for (int i = 0; i < visibleQuestions.Count; i++)
                    {
                        var q = visibleQuestions[i];
                        bool blur = isFreemium && BlurAt(i);
                        col.Item().PaddingBottom(3).Row(row =>
                        {
                            row.AutoItem().PaddingRight(6).Text($"{i + 1}.")
                                .FontColor(blur ? BlurBlockColor : AccentYellow).Bold().FontSize(11);
                            if (blur)
                                row.RelativeItem().Element(e => BlurifyTextBlock(e, q, labels));
                            else
                                row.RelativeItem().Text(q).FontSize(10);
                        });
                    }
                    // Mandatory short MyMedicalApp.NET disclaimer right below the list.
                    col.Item().PaddingTop(2).Background("#FFF7E6")
                        .Padding(8).Text(labels.DoctorQuestionsDisclaimer)
                        .FontSize(8).Italic().FontColor(MutedText);
                }

                // LOINC source legend
                if (r.KeyResults != null && r.KeyResults.Count > 0)
                {
                    col.Item().PaddingTop(4).Text(t =>
                    {
                        t.Span("● ").FontSize(8).FontColor(LoincSourceBadge.GetPdfColor(LoincSourceBadge.AnchorSource));
                        t.Span(Loc.T("LoincSourceLegendVerified"))
                            .FontSize(8).FontColor(MutedText);
                        t.Span("   ·   ").FontSize(8).FontColor(MutedText);
                        t.Span("● ").FontSize(8).FontColor(LoincSourceBadge.GetPdfColor(LoincSourceBadge.SemanticSource));
                        t.Span(Loc.T("LoincSourceLegendAuto"))
                            .FontSize(8).FontColor(MutedText);
                    });
                }

                // Disclaimer
                if (!string.IsNullOrWhiteSpace(r.Disclaimer))
                {
                    col.Item().Element(e => Section(e, labels.Disclaimer));
                    col.Item().Text(r.Disclaimer!).FontSize(9).Italic().FontColor(MutedText);
                }

                // Final freemium CTA — restate the upgrade message at the bottom.
                if (isFreemium)
                {
                    col.Item().PaddingTop(12).Background("#E8F5E9").BorderLeft(4).BorderColor(AccentGreen)
                        .Padding(10).Column(b =>
                        {
                            b.Item().Text(labels.FreemiumCtaTitle)
                                .FontSize(12).Bold().FontColor("#1B5E20");
                            b.Item().PaddingTop(3).Text(t =>
                                AppendHighlighted(t, labels.FreemiumCtaBody,
                                    labels.FreemiumFreeWord, 10, "#1B5E20"));
                            b.Item().Element(e => UnlockButton(e, labels));
                        });
                }
            });
        }

        // -------------------- Footer --------------------
        private static void ComposeFooter(IContainer container, LocalizedLabels labels)
        {
            container.Column(col =>
            {
                col.Spacing(3);
                col.Item().PaddingTop(6).LineHorizontal(1).LineColor(BrandColor);

                col.Item().AlignCenter().Text(labels.Tagline)
                    .FontSize(10).Italic().FontColor(BrandColor);

                col.Item().AlignCenter().Text("www.mymedicalapp.net")
                    .FontSize(9).FontColor(BrandColor).Bold();

                col.Item().AlignCenter().Text(text =>
                {
                    text.Span($"{labels.GeneratedOn}: {DateTime.Now:yyyy-MM-dd HH:mm}   |   ")
                        .FontSize(8).FontColor(MutedText);
                    text.Span(labels.Page + " ").FontSize(8).FontColor(MutedText);
                    text.CurrentPageNumber().FontSize(8).FontColor(MutedText);
                    text.Span(" / ").FontSize(8).FontColor(MutedText);
                    text.TotalPages().FontSize(8).FontColor(MutedText);
                });

                if (!string.IsNullOrWhiteSpace(labels.ProcessingMode))
                {
                    col.Item().AlignCenter().Text(labels.ProcessingMode)
                        .FontSize(7).Italic().FontColor(MutedText);
                }
            });
        }

        // -------------------- Freemium CTA helpers --------------------

        /// <summary>
        /// Clickable orange button that opens the credit-purchase page. Rendered
        /// 3x in a freemium report (top, after the results table, bottom) so the
        /// reader always has the "unlock for FREE" action one tap away.
        /// </summary>
        private static void UnlockButton(IContainer e, LocalizedLabels labels)
        {
            e.PaddingTop(8).AlignCenter()
                .Hyperlink(BuyCreditsUrl)
                .Background(CtaOrange)
                .PaddingVertical(8).PaddingHorizontal(18)
                .Text(labels.FreemiumUnlockButton)
                .FontSize(11).Bold().FontColor(Colors.White);
        }

        /// <summary>
        /// Writes <paramref name="text"/> into a text descriptor, painting every
        /// occurrence of <paramref name="word"/> (e.g. "GRATUIT" / "FREE") in bold red.
        /// </summary>
        private static void AppendHighlighted(TextDescriptor t, string text, string word,
            float fontSize, string baseColor)
        {
            if (string.IsNullOrWhiteSpace(text)) return;

            if (string.IsNullOrWhiteSpace(word))
            {
                t.Span(text).FontSize(fontSize).FontColor(baseColor);
                return;
            }

            int cursor = 0;
            while (cursor < text.Length)
            {
                int hit = text.IndexOf(word, cursor, StringComparison.OrdinalIgnoreCase);
                if (hit < 0)
                {
                    t.Span(text[cursor..]).FontSize(fontSize).FontColor(baseColor);
                    break;
                }

                if (hit > cursor)
                    t.Span(text[cursor..hit]).FontSize(fontSize).FontColor(baseColor);

                t.Span(text.Substring(hit, word.Length))
                    .FontSize(fontSize).Bold().FontColor(AccentRed);

                cursor = hit + word.Length;
            }
        }

        // -------------------- Helper parts --------------------
        private static void Section(IContainer e, string title)
        {
            e.Column(col =>
            {
                col.Spacing(3);
                col.Item().Text(title).FontSize(12).Bold().FontColor(BrandColor);
                col.Item().LineHorizontal(0.5f).LineColor(BrandColor);
            });
        }

        private static void PatientInfoTable(IContainer e, PatientInfo p, LocalizedLabels labels)
        {
            e.PaddingVertical(4).Column(col =>
            {
                col.Spacing(3);
                InfoRow(col, labels.Name, p.Name);
                InfoRow(col, labels.Age, p.Age);
                InfoRow(col, labels.Sex, p.Sex);
                InfoRow(col, labels.DateTaken, p.DateTaken);
                InfoRow(col, labels.Laboratory, p.Laboratory);
                InfoRow(col, labels.DoctorRequesting, p.DoctorRequesting);
            });
        }

        private static void InfoRow(ColumnDescriptor col, string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            col.Item().Row(row =>
            {
                row.ConstantItem(140).Text(label + ":").SemiBold().FontColor(MutedText).FontSize(10);
                row.RelativeItem().Text(value).FontSize(10);
            });
        }

        private static void KeyResultsTable(IContainer e, List<KeyResult> results, LocalizedLabels labels, bool isFreemium)
        {
            e.PaddingVertical(4).Table(t =>
            {
                t.ColumnsDefinition(c =>
                {
                    c.RelativeColumn(5);   // parameter + explanation + LOINC
                    c.RelativeColumn(2);   // value + unit
                    c.RelativeColumn(2);   // reference
                    c.RelativeColumn(1);   // status (arrow)
                });

                t.Header(h =>
                {
                    h.Cell().PaddingBottom(4).Text(labels.Parameter).SemiBold().FontColor(BrandColor).FontSize(10);
                    h.Cell().PaddingBottom(4).AlignRight().Text(labels.Value).SemiBold().FontColor(BrandColor).FontSize(10);
                    h.Cell().PaddingBottom(4).AlignCenter().Text(labels.Reference).SemiBold().FontColor(BrandColor).FontSize(10);
                    h.Cell().PaddingBottom(4).AlignCenter().Text(labels.Status).SemiBold().FontColor(BrandColor).FontSize(10);
                });

                // Track the panel header of the previous row so we only emit
                // the group header once per contiguous block of parameters.
                // Preserves Gemini's key_results order (== PDF section order).
                string? lastHeader = null;
                bool firstIteration = true;

                for (int i = 0; i < results.Count; i++)
                {
                    var r = results[i];
                    var (arrow, color) = StatusArrow(r.Status);
                    bool blur = isFreemium && BlurAt(i);

                    // Group header row (span all 4 columns) — emitted only when
                    // panel_header_raw changes vs. the previous row. Contains
                    // the verbatim panel/section header text copied by Gemini
                    // from the original PDF (e.g. "Hemoleucograma completa -
                    // Sange - Spectroscopie de impedanta ... (PENTRA ES 60)").
                    // Not blurred for freemium: it is not PHI, only metadata.
                    var currentHeader = string.IsNullOrWhiteSpace(r.PanelHeaderRaw)
                        ? null : r.PanelHeaderRaw!.Trim();
                    bool headerChanged = firstIteration ||
                        !string.Equals(currentHeader, lastHeader, StringComparison.Ordinal);
                    if (headerChanged && !string.IsNullOrWhiteSpace(currentHeader))
                    {
                        // Nested panel headers are concatenated by Gemini using
                        // " | " between outermost and innermost levels (see
                        // GeminiMedicalInterpretationService PANEL_HEADER rule 3).
                        // Render each level on its own visual line so the user can
                        // read the full hierarchy without horizontal overflow:
                        //   HEMATOLOGIE
                        //   1. Examen citologic al frotiului sanguin -Sange - Microscopie optica ...
                        var headerLevels = currentHeader!.Split(
                            new[] { " | " },
                            StringSplitOptions.RemoveEmptyEntries);
                        t.Cell().ColumnSpan(4).PaddingTop(6).PaddingBottom(2).Column(headerCol =>
                        {
                            foreach (var level in headerLevels)
                            {
                                var trimmed = level.Trim();
                                if (trimmed.Length == 0) continue;
                                headerCol.Item().Text(trimmed)
                                    .SemiBold().Italic().FontSize(9).FontColor(BrandColor);
                            }
                        });
                    }
                    lastHeader = currentHeader;
                    firstIteration = false;

                    // Parameter cell: name + inline analyte metadata only. The explanation
                    // and the LOINC line go on a full-width detail row below, so the
                    // value / reference / status cells never leave empty space under them.
                    var caption = blur ? null : AnalyteLineDisplay.Clean(r.AnalyteLineRaw, r.Parameter, r.Value, r.Unit, r.ReferenceRange);
                    t.Cell().PaddingVertical(4).BorderTop(0.25f).BorderColor(Colors.Grey.Lighten2)
                        .Background(blur ? BlurRowBackground : Colors.White)
                        .Column(c =>
                        {
                            if (blur)
                            {
                                c.Item().Text(BlockText(r.Parameter ?? "Parameter", 18))
                                    .SemiBold().FontSize(10).FontColor(BlurBlockColor);
                            }
                            else
                            {
                                c.Item().Text(r.Parameter).SemiBold().FontSize(10).FontColor(color);
                                // Inline analyte metadata copied verbatim from the PDF row
                                // (specimen + method + analyzer, e.g.
                                // "-Ser - Turbidimetrie (ABX PENTRA C400 ISE)").
                                if (caption != null)
                                    c.Item().PaddingTop(1).Text(caption)
                                        .Italic().FontSize(8).FontColor(MutedText);
                            }
                        });

                    // Value cell
                    t.Cell().PaddingVertical(4).BorderTop(0.25f).BorderColor(Colors.Grey.Lighten2)
                        .Background(blur ? BlurRowBackground : Colors.White)
                        .AlignRight().Text(text =>
                        {
                            if (blur)
                            {
                                text.Span("████").FontSize(10).SemiBold().FontColor(BlurBlockColor);
                            }
                            else
                            {
                                text.Span(r.Value ?? "-").FontSize(10).SemiBold().FontColor(color);
                                if (!string.IsNullOrWhiteSpace(r.Unit))
                                    text.Span(" " + r.Unit).FontSize(9).FontColor(MutedText);
                            }
                        });

                    // Reference cell (short form when the text is long; full text on a note row below)
                    bool refIsLong = !blur && ReferenceRangeDisplay.IsLong(r.ReferenceRange);
                    t.Cell().PaddingVertical(4).BorderTop(0.25f).BorderColor(Colors.Grey.Lighten2)
                        .Background(blur ? BlurRowBackground : Colors.White)
                        .AlignCenter().Text(blur ? "█████" : ReferenceRangeDisplay.Short(r.ReferenceRange))
                        .FontSize(9).FontColor(blur ? BlurBlockColor : MutedText);

                    // Status cell
                    t.Cell().PaddingVertical(4).BorderTop(0.25f).BorderColor(Colors.Grey.Lighten2)
                        .Background(blur ? BlurRowBackground : Colors.White)
                        .AlignCenter().Text(blur ? "?" : arrow)
                        .FontSize(12).Bold().FontColor(blur ? BlurBlockColor : color);

                    if (refIsLong)
                        PdfBranding.ReferenceNoteRow(t, 4, labels.Reference, ReferenceRangeDisplay.Full(r.ReferenceRange));

                    // Full-width detail row: explanation + LOINC line (blurred bars for
                    // locked freemium rows).
                    bool hasDetail = blur || !string.IsNullOrWhiteSpace(r.Explanation) || !string.IsNullOrWhiteSpace(r.LoincCode);
                    if (hasDetail)
                    {
                        t.Cell().ColumnSpan(4).PaddingTop(0).PaddingBottom(4)
                            .Background(blur ? BlurRowBackground : Colors.White)
                            .Column(c =>
                            {
                                if (blur)
                                {
                                    c.Item().Text(BlockText("explanation", 110))
                                        .FontSize(8).FontColor(BlurBlockColor);
                                    c.Item().PaddingTop(2).Text(text =>
                                    {
                                        text.Span("▪ ").FontSize(8).FontColor(MutedText);
                                        text.Span(labels.FreemiumLockedLabel).FontSize(7).Italic().FontColor(MutedText);
                                    });
                                    return;
                                }
                                if (!string.IsNullOrWhiteSpace(r.Explanation))
                                    c.Item().Text(r.Explanation).FontSize(8).FontColor(MutedText);
                                if (!string.IsNullOrWhiteSpace(r.LoincCode))
                                {
                                    c.Item().PaddingTop(2).Text(text =>
                                    {
                                        text.Span("LOINC ").FontSize(7).FontColor(MutedText);
                                        text.Span(r.LoincCode!).FontSize(7).SemiBold().FontColor(MutedText);
                                        if (!string.IsNullOrWhiteSpace(r.LoincLongName))
                                        {
                                            text.Span("  ·  ").FontSize(7).FontColor(MutedText);
                                            text.Span(r.LoincLongName!).FontSize(7).FontColor(MutedText);
                                        }
                                        text.Span("  ").FontSize(7);
                                        text.Span("●").FontSize(8)
                                            .FontColor(LoincSourceBadge.GetPdfColor(r.LoincSource));
                                        if (!LoincSourceBadge.IsVerified(r.LoincSource) && r.LoincScore.HasValue)
                                        {
                                            text.Span($" {(int)System.Math.Round(r.LoincScore.Value * 100)}%")
                                                .FontSize(7).FontColor(MutedText);
                                        }
                                    });
                                }
                            });
                    }
                }
            });
        }

        private static void AbnormalFindingBlock(IContainer e, AbnormalFinding f, KeyResult? src, bool blur, LocalizedLabels labels)
        {
            // Color by the VALUE of the analyte (red = high, blue = low,
            // mustard = borderline). Severity stays as a fallback for old
            // interpretations where the analyte can no longer be matched.
            var status = src?.Status?.Trim().ToLowerInvariant();
            var severityColor = status switch
            {
                "high" => AccentRed,
                "low" => AccentBlue,
                "borderline" => AccentYellow,
                _ => f.Severity switch
                {
                    "severe" => AccentRed,
                    "moderate" => AccentYellow,
                    _ => AccentBlue
                }
            };
            e.PaddingVertical(3).Row(row =>
            {
                row.ConstantItem(6).Background(blur ? BlurBlockColor : severityColor);
                row.ConstantItem(6);
                row.RelativeItem().Column(c =>
                {
                    if (blur)
                    {
                        c.Item().Text(BlockText(f.Parameter ?? "Parameter", 22))
                            .Bold().FontSize(10).FontColor(BlurBlockColor);
                        c.Item().Text(BlockText(f.Explanation ?? "explanation explanation", 60))
                            .FontSize(9).FontColor(BlurBlockColor);
                        c.Item().PaddingTop(1).Text(t =>
                        {
                            t.Span("▪ ").FontSize(8).FontColor(MutedText);
                            t.Span(labels.FreemiumLockedLabel).FontSize(7).Italic().FontColor(MutedText);
                        });
                    }
                    else
                    {
                        c.Item().Text(t =>
                        {
                            t.Span(f.Parameter).Bold().FontSize(10).FontColor(severityColor);
                            if (!string.IsNullOrWhiteSpace(src?.Value))
                            {
                                t.Span("  —  ").FontSize(10).FontColor(severityColor);
                                t.Span(src!.Value!).Bold().FontSize(10).FontColor(severityColor);
                                if (!string.IsNullOrWhiteSpace(src.Unit))
                                    t.Span(" " + src.Unit).FontSize(9).FontColor(severityColor);
                            }
                        });
                        if (!string.IsNullOrWhiteSpace(f.Explanation))
                            c.Item().Text(f.Explanation).FontSize(9);
                    }
                });
            });
        }

        // -------------------- Freemium helpers --------------------

        /// <summary>
        /// Intercalated blur pattern: hides ~60% of items in a list while keeping
        /// visible items distributed (positions 0 and 3 visible, 1, 2, 4 hidden,
        /// then the pattern repeats). Gives a natural "you see some, you miss
        /// most" feel rather than a clean truncation at the end.
        /// </summary>
        private static bool BlurAt(int index) => (index % 5) is 1 or 2 or 4;

        /// <summary>
        /// Single source of truth for the freemium redaction pattern (~60% hidden),
        /// exposed so the on-screen report (ReportScreenViewModel) hides exactly the
        /// same items as the PDF and the two can never drift apart.
        /// </summary>
        public static bool IsRedactedAt(int index) => BlurAt(index);

        /// <summary>
        /// Replaces visible text characters with the Unicode full block "█"
        /// using approximately the same width as the original, so the line
        /// still looks like a real text row.
        /// </summary>
        private static string BlockText(string original, int approxLength)
        {
            int len = Math.Clamp(string.IsNullOrEmpty(original) ? approxLength : original.Length, 6, approxLength);
            return new string('█', len);
        }

        /// <summary>
        /// Renders a single text item as a gray redacted block — used inside
        /// risk-factor and abnormal-finding lists.
        /// </summary>
        private static void BlurifyTextBlock(IContainer e, string original, LocalizedLabels labels)
        {
            e.Column(c =>
            {
                c.Item().Text(BlockText(original, 60)).FontSize(10).FontColor(BlurBlockColor);
                c.Item().Text(t =>
                {
                    t.Span("▪ ").FontSize(8).FontColor(MutedText);
                    t.Span(labels.FreemiumLockedLabel).FontSize(7).Italic().FontColor(MutedText);
                });
            });
        }

        /// <summary>
        /// Sentence-level intercalated blur for free-text fields (Correlations,
        /// Recommendations). Splits on sentence boundaries and replaces ~60%
        /// of sentences with gray block text, keeping the rest readable.
        /// </summary>
        private static void BlurifySentenceText(IContainer e, string original, LocalizedLabels labels)
        {
            _ = labels; // labels reserved for future per-sentence "[locked]" annotations
            var sentences = Regex.Split(original, @"(?<=[\.\!\?])\s+")
                                 .Where(s => !string.IsNullOrWhiteSpace(s))
                                 .ToList();

            if (sentences.Count == 0)
            {
                e.Text(original).FontSize(10);
                return;
            }

            e.Text(t =>
            {
                for (int i = 0; i < sentences.Count; i++)
                {
                    if (BlurAt(i))
                    {
                        t.Span(BlockText(sentences[i], Math.Min(sentences[i].Length, 90)))
                            .FontSize(10).FontColor(BlurBlockColor);
                        t.Span(" ");
                    }
                    else
                    {
                        t.Span(sentences[i]).FontSize(10);
                        t.Span(" ");
                    }
                }
            });
        }

        // One sentence per line with a bullet and a hanging indent — easier to read than one block.
        private static readonly Regex SentenceSplitRx = new(@"(?<=[\.\!\?;])\s+(?=[\p{Lu}0-9„""(«¿¡])", RegexOptions.Compiled);

        public static List<string> SplitSentences(string text) =>
            Regex.Split(text.Replace("\r", ""), @"\n+")
                .Select(l => Regex.Replace(l.Trim(), @"^[\-\*•·–]\s*", ""))
                .Where(l => l.Length > 0)
                .SelectMany(l => SentenceSplitRx.Split(l))
                .Select(x => x.Trim())
                .Where(x => x.Length > 0)
                .ToList();

        private static void SentenceList(IContainer e, string text)
        {
            var sentences = SplitSentences(text);
            if (sentences.Count <= 1) { e.Text(text.Trim()).FontSize(10).LineHeight(1.3f); return; }
            e.Column(c =>
            {
                c.Spacing(4);
                foreach (var sentence in sentences)
                    c.Item().Row(row =>
                    {
                        row.ConstantItem(14).PaddingLeft(2).Text("•").FontSize(10).FontColor(Colors.Grey.Darken1);
                        row.RelativeItem().Text(sentence).FontSize(10).LineHeight(1.3f);
                    });
            });
        }

        private static (string arrow, string color) StatusArrow(string status) => status?.ToLowerInvariant() switch
        {
            "high" => ("\u2191", AccentRed),       // ↑ red
            "low" => ("\u2193", AccentBlue),       // ↓ blue
            "borderline" => ("\u2248", AccentYellow), // ≈ yellow
            _ => ("\u2713", AccentGreen),          // ✓ green (normal)
        };
    }

    /// <summary>Labels for PDF text, localized per user's UI language.</summary>
    public class LocalizedLabels
    {
        public string BrandTitle { get; set; } = "";
        public string BrandSubtitle { get; set; } = "";
        public string Tagline { get; set; } = "";
        public string PatientInfo { get; set; } = "";
        public string Name { get; set; } = "";
        public string Age { get; set; } = "";
        public string Sex { get; set; } = "";
        public string DateTaken { get; set; } = "";
        public string Laboratory { get; set; } = "";
        public string DoctorRequesting { get; set; } = "";
        public string Summary { get; set; } = "";
        public string RiskFactors { get; set; } = "";
        public string RiskFactorsDisclaimer { get; set; } = "";
        public string KeyResults { get; set; } = "";
        public string Parameter { get; set; } = "";
        public string Value { get; set; } = "";
        public string Reference { get; set; } = "";
        public string Status { get; set; } = "";
        public string AbnormalFindings { get; set; } = "";
        public string Correlations { get; set; } = "";
        public string Recommendations { get; set; } = "";
        public string DoctorQuestions { get; set; } = "";
        public string DoctorQuestionsDisclaimer { get; set; } = "";
        public string Disclaimer { get; set; } = "";
        public string GeneratedOn { get; set; } = "";
        public string Page { get; set; } = "";

        // Freemium-only labels
        public string FreemiumBannerTitle { get; set; } = "";
        public string FreemiumBannerBody { get; set; } = "";
        public string FreemiumWatermarkText { get; set; } = "";
        public string FreemiumLockedLabel { get; set; } = "";
        public string FreemiumCtaTitle { get; set; } = "";
        public string FreemiumCtaBody { get; set; } = "";
        public string FreemiumAttentionWord { get; set; } = "";
        public string FreemiumAttentionLine { get; set; } = "";
        public string FreemiumFreeWord { get; set; } = "";
        public string FreemiumUnlockButton { get; set; } = "";

        public string ProcessingMode { get; set; } = "";

        /// <summary>Builds the label set using the current UI culture's translations.</summary>
        public static LocalizedLabels ForCurrentUi() => new()
        {
            BrandTitle = "MyMedicalApp.NET",
            BrandSubtitle = Loc.T("BrandSubtitle"),
            Tagline = Loc.T("Tagline"),
            PatientInfo = Loc.T("PatientInfoSection"),
            Name = Loc.T("PatientName"),
            Age = Loc.T("PatientAge"),
            Sex = Loc.T("PatientSex"),
            DateTaken = Loc.T("DateTaken"),
            Laboratory = Loc.T("Laboratory"),
            DoctorRequesting = Loc.T("DoctorRequesting"),
            Summary = Loc.T("SummarySection"),
            RiskFactors = Loc.T("RiskFactorsSection"),
            RiskFactorsDisclaimer = Loc.T("RiskFactorsDisclaimer"),
            KeyResults = Loc.T("KeyResultsSection"),
            Parameter = Loc.T("Parameter"),
            Value = Loc.T("ValueLabel"),
            Reference = Loc.T("ReferenceRange"),
            Status = Loc.T("Status"),
            AbnormalFindings = Loc.T("AbnormalFindingsSection"),
            Correlations = Loc.T("CorrelationsSection"),
            Recommendations = Loc.T("RecommendationsSection"),
            DoctorQuestions = Loc.T("DoctorQuestionsSection"),
            DoctorQuestionsDisclaimer = Loc.T("DoctorQuestionsDisclaimer"),
            Disclaimer = Loc.T("DisclaimerSection"),
            GeneratedOn = Loc.T("GeneratedOn"),
            Page = Loc.T("Page"),
            FreemiumBannerTitle = Loc.T("PdfFreemiumBannerTitle"),
            FreemiumBannerBody = Loc.T("PdfFreemiumBannerBody"),
            FreemiumWatermarkText = Loc.T("PdfFreemiumWatermark"),
            FreemiumLockedLabel = Loc.T("PdfFreemiumLockedLabel"),
            FreemiumCtaTitle = Loc.T("PdfFreemiumCtaTitle"),
            FreemiumCtaBody = Loc.T("PdfFreemiumCtaBody"),
            FreemiumAttentionWord = Loc.T("PdfFreemiumAttentionWord"),
            FreemiumAttentionLine = Loc.T("PdfFreemiumAttentionLine"),
            FreemiumFreeWord = Loc.T("PdfFreemiumFreeWord"),
            FreemiumUnlockButton = Loc.T("PdfFreemiumUnlockButton")
        };
    }
}
