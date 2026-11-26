using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace AvitoMap.App;

/// <summary>
/// Keeps the user's API key out of a readable text file.
///
/// On Windows the key is sealed with DPAPI under the current user account: the
/// bytes on disk are useless to another account on the same machine, and useless
/// on any other machine. That is the right shape for this secret — it belongs to
/// one person at one keyboard, and it is worth money if it leaks.
///
/// Elsewhere there is no equivalent without pulling in a keyring dependency, so
/// the key is stored as-is and <see cref="IsEncrypted"/> says so. The settings
/// panel repeats that to the user rather than implying a protection that is not
/// there — a false claim about where a secret is safe is worse than no claim.
/// </summary>
public static class SecretStore
{
    private const string Marker = "dpapi:";

    public static bool IsEncrypted => OperatingSystem.IsWindows();

    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain) || !OperatingSystem.IsWindows()) return plain;

        try
        {
            return Marker + Convert.ToBase64String(Seal(Encoding.UTF8.GetBytes(plain)));
        }
        catch (Exception)
        {
            // A key we cannot seal is still a key the user typed in; losing it
            // would be a worse outcome than storing it plainly.
            return plain;
        }
    }

    public static string Unprotect(string stored)
    {
        if (!stored.StartsWith(Marker, StringComparison.Ordinal)) return stored;
        if (!OperatingSystem.IsWindows()) return "";

        try
        {
            return Encoding.UTF8.GetString(Open(Convert.FromBase64String(stored[Marker.Length..])));
        }
        catch (Exception)
        {
            // Copied from another machine or another account: the blob cannot be
            // opened here. Empty rather than garbage, so the panel shows it as
            // missing and the user simply pastes the key again.
            return "";
        }
    }

    // The OS check is on the callers above; these carry the attribute so the
    // platform analyzer can see the guard rather than inferring a bare call.
    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static byte[] Seal(byte[] plain) =>
        ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);

    [System.Runtime.Versioning.SupportedOSPlatform("windows")]
    private static byte[] Open(byte[] sealed_) =>
        ProtectedData.Unprotect(sealed_, null, DataProtectionScope.CurrentUser);
}
