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

        /// <summary>Plain text for WhatsApp / SMS / e-mail; the link is appended by the caller.</summary>
        public static string ShareText() =>
            Loc.T("RefShareIntro") + "\n" +
            string.Join("\n", Features().Select(f => "✅ " + f)) + "\n\n" +
            string.Format(Loc.T("RefShareOffer"), ReferralService.FriendDiscountPercent);

        public static string EmailHtml(string link, string code)
        {
            var pct = ReferralService.FriendDiscountPercent;
            string E(string s) => WebUtility.HtmlEncode(s);
            var feats = string.Join("", Features().Select(f =>
                $"<li style=\"margin:4px 0\">&#9989; {E(f)}</li>"));
            return $@"<div style=""font-family:Arial,sans-serif;max-width:600px;margin:0 auto;color:#1f2d24"">
  <p style=""background:#FFF6DD;border:1px dashed #E0B341;border-radius:10px;padding:12px 14px;font-size:14px"">{E(Loc.T("RefEmailMeNote"))}</p>
  <div style=""border:1px solid #DDE8E0;border-radius:16px;overflow:hidden"">
    <div style=""background:#2E7D4F;color:#fff;padding:18px 22px"">
      <div style=""font-size:13px;opacity:.85"">www.MyMedicalApp.net</div>
      <div style=""font-size:22px;font-weight:bold;margin-top:4px"">{E(Loc.T("RefImgTitle"))}</div>
    </div>
    <div style=""padding:20px 22px"">
      <div style=""font-size:42px;font-weight:800;color:#2E7D4F;line-height:1"">&minus;{pct}%</div>
      <div style=""font-size:15px;margin-bottom:14px"">{E(Loc.T("RefImgOff"))}</div>
      <p style=""margin:0 0 6px;font-weight:bold"">{E(Loc.T("RefImgWhat"))}</p>
      <ul style=""list-style:none;padding:0;margin:0 0 16px"">{feats}</ul>
      <p style=""margin:0 0 14px"">{E(Loc.T("RefJoinCodeLabel"))} <b style=""font-family:monospace;font-size:18px;letter-spacing:2px"">{E(code)}</b></p>
      <a href=""{E(link)}"" style=""display:inline-block;background:#F4B63F;color:#1f2d24;text-decoration:none;font-weight:bold;padding:12px 22px;border-radius:999px"">{E(string.Format(Loc.T("RefJoinCta"), pct))}</a>
      <p style=""font-size:12px;color:#5b6b60;margin:14px 0 0"">{E(link)}</p>
    </div>
  </div>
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
