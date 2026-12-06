using System.Net;
using QRCoder;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace MedicalApp.Services
{
    /// <summary>Ready-to-forward invitation: share text, e-mail HTML and a downloadable PNG card (with QR).</summary>
    public static class ReferralInvite
    {
        public const int FeatureCount = 7;

        public static IEnumerable<string> Features() =>
            Enumerable.Range(1, FeatureCount).Select(i => Loc.T("RefFeat" + i));

        private static string Offer() =>
            string.Format(Loc.T("RefShareOffer"), ReferralService.FriendDiscountPercent).TrimEnd(':', ' ', '：') + ".";

        /// <summary>The one invitation text used everywhere: WhatsApp, SMS, e-mail, copy, plain-text e-mail part.</summary>
        public static string FullText(string link, string code) =>
            "🎁 " + Loc.T("RefInviteHeader").ToUpperInvariant() + "\n\n" +
            Loc.T("RefShareIntro") + "\n" +
            string.Join("\n", Features().Select(f => "✅ " + f)) + "\n\n" +
            "👉 " + Offer() + "\n" +
            Loc.T("RefInviteJoinHere") + "\n" + link + "\n\n" +
            "🔑 " + Loc.T("RefJoinCodeLabel") + " " + code + "\n" +
            "🎉 " + Loc.T("RefJoinStep2");

        /// <summary>Same text, lightly coloured; only simple tags so it survives "Forward" in any mail app.</summary>
        public static string EmailHtml(string link, string code)
        {
            string E(string s) => WebUtility.HtmlEncode(s);
            var feats = string.Join("<br>", Features().Select(f => "&#9989; " + E(f)));
            var l = E(link);
            return $@"<div style=""font-family:Arial,Helvetica,sans-serif;font-size:15px;line-height:1.55;color:#1f2d24;max-width:600px"">
<p style=""color:#6b7b70;font-size:13px;margin:0 0 4px"">{E(Loc.T("RefEmailMeNote"))}</p>
<p style=""margin:0 0 18px;color:#c9d6cd"">────────────────────────</p>
<p style=""margin:0 0 14px;font-size:20px;font-weight:bold;color:#2E7D4F"">&#127873; {E(Loc.T("RefInviteHeader").ToUpperInvariant())}</p>
<p style=""margin:0 0 6px"">{E(Loc.T("RefShareIntro"))}</p>
<p style=""margin:0 0 16px"">{feats}</p>
<p style=""margin:0 0 4px;font-weight:bold;color:#B7791F;font-size:16px"">&#128073; {E(Offer())}</p>
<p style=""margin:0 0 2px"">{E(Loc.T("RefInviteJoinHere"))}</p>
<p style=""margin:0 0 16px;font-size:17px""><a href=""{l}"" style=""color:#1a5fb4;font-weight:bold"">{l}</a></p>
<p style=""margin:0 0 2px"">&#128273; {E(Loc.T("RefJoinCodeLabel"))} <b style=""color:#2E7D4F;letter-spacing:1px"">{E(code)}</b></p>
<p style=""margin:0"">&#127881; {E(Loc.T("RefJoinStep2"))}</p>
</div>";
        }

        /// <summary>1080×1350 PNG invitation card (portrait, WhatsApp / Instagram friendly).</summary>
        public static byte[] ImagePng(string link, string code)
        {
            QuestPDF.Settings.License = LicenseType.Community;
            var pct = ReferralService.FriendDiscountPercent;
            byte[] qr;
            using (var gen = new QRCodeGenerator())
            using (var data = gen.CreateQrCode(link, QRCodeGenerator.ECCLevel.M))
                qr = new PngByteQRCode(data).GetGraphic(12, new byte[] { 0x1f, 0x2d, 0x24 }, new byte[] { 0xff, 0xff, 0xff });

            var doc = Document.Create(c => c.Page(page =>
            {
                page.Size(540, 675);
                page.Margin(0);
                page.PageColor("#F7F4EC");
                page.DefaultTextStyle(x => x.FontFamily(PdfBranding.FontChain).FontColor("#1f2d24"));
                page.Content().Column(col =>
                {
                    col.Item().Background("#2E7D4F").PaddingHorizontal(30).PaddingVertical(22).Column(h =>
                    {
                        h.Item().Text("MyMedicalApp").FontSize(13).Bold().FontColor("#CFE8D8");
                        h.Item().PaddingTop(4).Text(Loc.T("RefImgTitle")).FontSize(24).Bold().FontColor(Colors.White);
                    });
                    col.Item().PaddingHorizontal(30).PaddingTop(18).Row(r =>
                    {
                        r.AutoItem().Text($"−{pct}%").FontSize(64).ExtraBold().FontColor("#2E7D4F");
                        r.RelativeItem().PaddingLeft(14).AlignMiddle().Text(Loc.T("RefImgOff")).FontSize(16).SemiBold();
                    });
                    col.Item().PaddingHorizontal(30).PaddingTop(10).Text(Loc.T("RefImgWhat")).FontSize(13).Bold();
                    foreach (var f in Features())
                        col.Item().PaddingHorizontal(30).PaddingTop(5).Row(r =>
                        {
                            r.ConstantItem(20).Text("✓").FontSize(13).Bold().FontColor("#2E7D4F");
                            r.RelativeItem().Text(f).FontSize(13);
                        });
                    col.Item().PaddingHorizontal(30).PaddingTop(18).Background(Colors.White).Border(1).BorderColor("#DDE8E0")
                        .Padding(14).Row(r =>
                        {
                            r.ConstantItem(128).Image(qr);
                            r.RelativeItem().PaddingLeft(16).AlignMiddle().Column(cc =>
                            {
                                cc.Item().Text(Loc.T("RefJoinCodeLabel")).FontSize(11).FontColor("#5b6b60");
                                cc.Item().Text(code).FontSize(26).Bold().LetterSpacing(0.12f);
                                cc.Item().PaddingTop(8).Text(Loc.T("RefImgScan")).FontSize(10).FontColor("#5b6b60");
                                cc.Item().Text(link).FontSize(10).SemiBold().FontColor("#2E7D4F");
                            });
                        });
                    col.Item().PaddingHorizontal(30).PaddingTop(22).AlignCenter()
                        .Text(string.Format(Loc.T("RefJoinCta"), pct)).FontSize(18).Bold().FontColor("#2E7D4F");
                    col.Item().PaddingHorizontal(30).PaddingTop(4).AlignCenter()
                        .Text(Loc.T("RefJoinStep2")).FontSize(13).FontColor("#5b6b60");
                    col.Item().ExtendVertical().AlignBottom().Background("#F4B63F").PaddingVertical(12).AlignCenter()
                        .Text("www.MyMedicalApp.net").FontSize(14).Bold();
                });
            }));
            return doc.GenerateImages(new ImageGenerationSettings { ImageFormat = ImageFormat.Png, RasterDpi = 144 }).First();
        }
    }
}
