using System.Security.Cryptography;
using System.Text;

namespace AgyDesk.Core.Security;

// Penyimpanan rahasia lokal menggunakan Windows DPAPI (CurrentUser) tanpa registry atau AppData
public static class DpapiSecretStore
{
    public const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("AgyDesk.Portable.Secret.v1");

    public static string Encrypt(string? plainText)
    {
        if (string.IsNullOrEmpty(plainText))
        {
            return string.Empty;
        }

        // Hanya lewati enkripsi ganda bila input benar-benar payload DPAPI yang valid dan bisa didekripsi
        if (plainText.StartsWith(Prefix, StringComparison.Ordinal) && TryDecrypt(plainText, out _))
        {
            return plainText;
        }

        var raw = Encoding.UTF8.GetBytes(plainText);
        var encrypted = ProtectedData.Protect(raw, Entropy, DataProtectionScope.CurrentUser);
        return Prefix + Convert.ToBase64String(encrypted);
    }

    public static bool TryDecrypt(string? storedValue, out string plainText)
    {
        plainText = string.Empty;
        if (string.IsNullOrEmpty(storedValue))
        {
            return true;
        }

        if (!storedValue.StartsWith(Prefix, StringComparison.Ordinal))
        {
            plainText = storedValue;
            return true;
        }

        try
        {
            var payload = Convert.FromBase64String(storedValue[Prefix.Length..]);
            var decrypted = ProtectedData.Unprotect(payload, Entropy, DataProtectionScope.CurrentUser);
            plainText = Encoding.UTF8.GetString(decrypted);
            return true;
        }
        catch (CryptographicException)
        {
            return false;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    public static string Decrypt(string? storedValue)
        => TryDecrypt(storedValue, out var plain) ? plain : string.Empty;

    public static string Mask(string? plainText)
    {
        if (string.IsNullOrWhiteSpace(plainText))
        {
            return string.Empty;
        }

        if (plainText.Length <= 8)
        {
            return new string('*', plainText.Length);
        }

        return $"{plainText[..4]}...{plainText[^4..]}";
    }
}
