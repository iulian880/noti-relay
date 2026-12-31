using System.IO;
using System.Security.Cryptography;

namespace NotiRelay;

/// <summary>Where NotiRelay keeps its data on this PC, encrypted for the current Windows user.</summary>
internal static class AppData
{
    public static readonly string Folder = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "NotiRelay");

    public static readonly IByteProtection Protection = new CurrentUserProtection();

    private sealed class CurrentUserProtection : IByteProtection
    {
        public byte[] Protect(byte[] plain) =>
            ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);

        public byte[] Unprotect(byte[] encrypted) =>
            ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
    }
}
