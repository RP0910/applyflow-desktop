using System.Security.Cryptography;

namespace ApplyFlow.Desktop.Host;

/// <summary>Windows data protection for the signed-in user.</summary>
internal static class Dpapi
{
    public static bool Available
    {
        get
        {
            try
            {
                byte[] sample = [1, 2, 3];
                return UnprotectBytes(ProtectBytes(sample)).AsSpan().SequenceEqual(sample);
            }
            catch
            {
                return false;
            }
        }
    }

    public static byte[] ProtectBytes(byte[] plain) =>
        ProtectedData.Protect(plain, optionalEntropy: null, DataProtectionScope.CurrentUser);

    public static byte[] UnprotectBytes(byte[] wrapped) =>
        ProtectedData.Unprotect(wrapped, optionalEntropy: null, DataProtectionScope.CurrentUser);
}
