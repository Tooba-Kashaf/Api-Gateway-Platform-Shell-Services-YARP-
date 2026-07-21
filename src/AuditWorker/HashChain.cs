using System.Security.Cryptography;
using System.Text;

namespace Platform.AuditWorker;

public static class HashChain
{
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    /// <summary>Deterministic hash over the record's canonical content + the prior hash.</summary>
    public static string Compute(AuditRecord r, string prevHash)
    {
        var canonical = string.Join('|',
            r.EventId, r.TenantId, r.SubjectId, r.Action, r.Resource,
            r.CorrelationId ?? "", r.OccurredAt.UtcDateTime.ToString("O"),
            r.Details ?? "", prevHash);

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }
}
