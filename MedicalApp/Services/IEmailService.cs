namespace MedicalApp.Services
{
    public interface IEmailService
    {
        /// <summary>HTML + plain-text alternative (mail apps that can't show HTML display the text).</summary>
        Task SendEmailAsync(string toEmail, string subject, string htmlBody, string textBody) => SendEmailAsync(toEmail, subject, htmlBody);

        Task SendEmailAsync(string toEmail, string subject, string htmlBody);

        Task SendEmailWithAttachmentAsync(
            string toEmail,
            string subject,
            string htmlBody,
            byte[] attachmentBytes,
            string attachmentFileName);

        /// <summary>
        /// Sends an email with multiple attachments.
        /// Each attachment is a tuple of (bytes, file name, mime type).
        /// Example mime types: "application/pdf", "text/plain", "application/json".
        /// </summary>
        Task SendEmailWithAttachmentsAsync(
            string toEmail,
            string subject,
            string htmlBody,
            IEnumerable<(byte[] Bytes, string FileName, string MimeType)> attachments);
    }
}
