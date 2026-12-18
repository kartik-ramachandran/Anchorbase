using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Anchorbase.Api.Security;

/// <summary>
/// Secrets the server must read back later (webhook signing secrets, remote agents' credentials), kept encrypted at rest
/// with the deployment's Data Protection keys. Those keys live in the control plane, so any server in any region can read
/// what another wrote. Values written before encryption existed carry no prefix and are read as they are.
/// </summary>
public sealed class SecretBox(IDataProtectionProvider protection)
{
    private const string Prefix = "dp1:";
    private readonly IDataProtector _protector = protection.CreateProtector("Anchorbase.Secrets.v1");

    public string Protect(string plain) => Prefix + _protector.Protect(plain);

    public string? ProtectOrNull(string? plain) => plain is null ? null : Protect(plain);

    public string Unprotect(string stored) =>
        stored.StartsWith(Prefix, StringComparison.Ordinal) ? _protector.Unprotect(stored[Prefix.Length..]) : stored;

    public string? UnprotectOrNull(string? stored) => stored is null ? null : Unprotect(stored);

    public static bool IsProtected(string? stored) => stored is not null && stored.StartsWith(Prefix, StringComparison.Ordinal);

    /// <summary>Encrypts secrets stored before encryption at rest existed. Runs on start, over each database; cheap once done.</summary>
    public async Task<int> EncryptExistingAsync(Data.AnchorDb db, CancellationToken ct)
    {
        var changed = 0;
        foreach (var hook in await db.Webhooks.Where(w => !w.Secret.StartsWith(Prefix)).ToListAsync(ct))
        {
            hook.Secret = Protect(hook.Secret);
            changed++;
        }

        foreach (var agent in await db.RemoteAgents.Where(a => a.AuthHeader != null && !a.AuthHeader.StartsWith(Prefix)).ToListAsync(ct))
        {
            agent.AuthHeader = Protect(agent.AuthHeader!);
            changed++;
        }

        if (changed > 0) await db.SaveChangesAsync(ct);
        return changed;
    }
}
