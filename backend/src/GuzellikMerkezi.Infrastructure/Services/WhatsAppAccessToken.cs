using GuzellikMerkezi.Application.Abstractions;
using GuzellikMerkezi.Domain.Entities;
using GuzellikMerkezi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace GuzellikMerkezi.Infrastructure.Services;

/// <summary>
/// Kurumun Meta erişim anahtarı: önce kuruma özel anahtar, yoksa platformun sistem anahtarı (tek Business Manager).
/// Gönderim (<see cref="WhatsAppService"/>) ve şablon listesi (<see cref="WhatsAppTemplateService"/>) aynı kuralı kullanır.
/// </summary>
internal static class WhatsAppAccessToken
{
    public static async Task<string?> ResolveAsync(GuzellikDbContext db, IEncryptionService encryption, WhatsAppSettings settings, CancellationToken ct)
    {
        string? token = null;
        if (!string.IsNullOrWhiteSpace(settings.AccessTokenEncrypted))
        {
            token = encryption.Decrypt(settings.AccessTokenEncrypted);
        }
        else
        {
            var platform = await db.PlatformIntegrationSettings.AsNoTracking().FirstOrDefaultAsync(ct);
            if (platform is { WhatsAppEnabled: true } && !string.IsNullOrWhiteSpace(platform.WhatsAppAccessTokenEncrypted))
                token = encryption.Decrypt(platform.WhatsAppAccessTokenEncrypted);
        }
        return string.IsNullOrWhiteSpace(token) ? null : token;
    }
}
