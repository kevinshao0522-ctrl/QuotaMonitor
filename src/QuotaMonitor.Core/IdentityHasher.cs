using System.Security.Cryptography;
using System.Text;

namespace QuotaMonitor.Core;

public static class IdentityHasher
{
    /// <summary>
    /// Computes an irreversible anonymous account key from a raw provider identity string.
    /// Raw emails or user IDs are never stored or logged.
    /// </summary>
    public static string? ComputeAccountKey(ProviderKind provider, string? rawIdentity)
    {
        if (string.IsNullOrWhiteSpace(rawIdentity))
            return null;

        var normalized = $"{provider.ToString().ToLowerInvariant()}:{rawIdentity.Trim().ToLowerInvariant()}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
        return Convert.ToHexString(bytes).ToLowerInvariant()[..24];
    }
}
