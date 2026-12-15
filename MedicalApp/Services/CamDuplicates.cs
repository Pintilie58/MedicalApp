using System.Security.Cryptography;
using MedicalApp.Models;

namespace MedicalApp.Services
{
    /// <summary>Finds a byte-identical PDF already waiting in this clinic's "De trimis" folder.</summary>
    public static class CamDuplicates
    {
        public static async Task<string?> FindIdenticalAsync(ICamFileStore files, Clinic clinic, byte[] content,
            CancellationToken ct = default)
        {
            byte[]? hash = null;
            foreach (var e in await files.ListAsync(clinic, CamFolder.Original, ".pdf", ct))
            {
                if (e.SizeBytes != content.LongLength) continue;
                var other = await files.ReadAsync(clinic, CamFolder.Original, e.Name, ct);
                if (other == null) continue;
                hash ??= SHA256.HashData(content);
                if (CryptographicOperations.FixedTimeEquals(hash, SHA256.HashData(other))) return e.Name;
            }
            return null;
        }
    }
}
