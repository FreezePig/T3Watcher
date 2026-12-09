using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace T3Watcher;

internal static class LocalGrantStore
{
    // Keep the original storage name and entropy so the renamed app can open existing DPAPI grants.
    private const string GrantStorageId = "T3ThreadMonitor";
    private static readonly string directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), GrantStorageId);

    public static OAuthGrant? Load(Uri endpoint)
    {
        string path = FilePath(endpoint);
        if (!File.Exists(path)) return null;
        try
        {
            byte[] raw = ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy(endpoint), DataProtectionScope.CurrentUser);
            try
            {
                return JsonSerializer.Deserialize<OAuthGrant>(raw) is { } grant && grant.ExpiresAt > DateTimeOffset.UtcNow ? grant : null;
            }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or JsonException)
        {
            return null;
        }
    }

    public static void Save(Uri endpoint, OAuthGrant grant)
    {
        Directory.CreateDirectory(directory);
        byte[] raw = JsonSerializer.SerializeToUtf8Bytes(grant);
        try
        {
            byte[] encrypted = ProtectedData.Protect(raw, Entropy(endpoint), DataProtectionScope.CurrentUser);
            string path = FilePath(endpoint);
            // A sibling file keeps a reader from seeing a partial DPAPI blob.
            string pending = path + ".pending-" + Guid.NewGuid().ToString("N");
            File.WriteAllBytes(pending, encrypted);
            File.Move(pending, path, overwrite: true);
        }
        finally { CryptographicOperations.ZeroMemory(raw); }
    }

    private static string FilePath(Uri endpoint) => Path.Combine(directory, Convert.ToHexString(Entropy(endpoint)) + ".dat");

    private static byte[] Entropy(Uri endpoint) => SHA256.HashData(Encoding.UTF8.GetBytes($"{GrantStorageId} v1 {endpoint.AbsoluteUri}"));
}
