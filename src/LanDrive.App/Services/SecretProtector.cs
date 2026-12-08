using System.Security.Cryptography;
using System.Text;
using LanDrive.Core.Connections;

namespace LanDrive.App.Services;

/// <summary>Passwords are encrypted with DPAPI for the current Windows user ("dpapi:" + Base64).</summary>
public sealed class SecretProtector : ISecretProtector
{
    private const string Prefix = "dpapi:";
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("LanDrive");

    public string Protect(string plain) =>
        Prefix + Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(plain), Entropy, DataProtectionScope.CurrentUser));

    public string Unprotect(string protectedValue)
    {
        if (!protectedValue.StartsWith(Prefix, StringComparison.Ordinal)) return protectedValue;
        return Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(protectedValue[Prefix.Length..]), Entropy,
            DataProtectionScope.CurrentUser));
    }
}
