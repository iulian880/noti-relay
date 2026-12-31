using System.IO;
using System.Security.Cryptography;

namespace NotiRelay;

/// <summary>Encrypts what is stored on disk. The app uses Windows DPAPI; tests use plain bytes.</summary>
internal interface IByteProtection
{
    byte[] Protect(byte[] plain);
    byte[] Unprotect(byte[] encrypted);
}

/// <summary>
/// A small encrypted file that is always replaced whole: written to a temporary file first and
/// then swapped in, so a crash or a power cut never leaves half a file behind.
/// </summary>
internal sealed class ProtectedFile(string path, IByteProtection protection)
{
    public string Path { get; } = path;

    public bool Exists => File.Exists(Path);

    /// <summary>The decrypted content, handed to <paramref name="parse"/> and wiped afterwards.</summary>
    public T Read<T>(Func<byte[], T> parse)
    {
        byte[] plain = protection.Unprotect(File.ReadAllBytes(Path));

        try
        {
            return parse(plain);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
        }
    }

    /// <summary>Encrypts and saves <paramref name="plain"/>, which is wiped afterwards.</summary>
    public void Write(byte[] plain)
    {
        string temporaryPath = Path + ".tmp";

        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(protection.Protect(plain));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporaryPath, Path, overwrite: true);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);

            if (File.Exists(temporaryPath))
                File.Delete(temporaryPath);
        }
    }

    /// <summary>Renames an unreadable file so it is kept, and returns its new name.</summary>
    public string SetAside()
    {
        string backupPath = Path + ".unreadable-" + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
        File.Move(Path, backupPath);
        return System.IO.Path.GetFileName(backupPath);
    }
}
