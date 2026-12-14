using System.Security.Cryptography;
using System.Text;
namespace MiniDesk.Windows.Security;

/// <summary>
/// Windows DPAPI (DataProtectionScope.CurrentUser) wrapper. Ciphertext is bound to the current Windows user
/// and to a purpose-specific entropy, so it cannot be decrypted by another account or reused for another purpose.
/// Plaintext is only handled as char/byte buffers that are zeroed here or by the caller; it is never logged.
/// </summary>
public static class CredentialVault
{
    public const string RdpPasswordPurpose="MiniDesk/RDP-Password/v1";
    public const string RelativeMouseTokenPurpose="MiniDesk/RelativeMouseToken/v1";
    public const string TaskRunnerTokenPurpose="MiniDesk/TaskRunnerToken/v1";
    /// <summary>Game login snapshots (game-accounts.json). Same entropy derivation as game_accounts.py, so both read one file format.</summary>
    public const string GameAccountPurpose="MiniDesk/GameAccount/v1";
    /// <summary>Byte payloads (for example registry snapshots). The caller zeroes <paramref name="plain"/> after use.</summary>
    public static byte[] ProtectBytes(ReadOnlySpan<byte> plain,string purpose)=>ProtectedData.Protect(plain.ToArray(),Entropy(purpose),DataProtectionScope.CurrentUser);
    /// <summary>The caller must zero the returned buffer (CryptographicOperations.ZeroMemory) after use.</summary>
    public static byte[] UnprotectBytes(byte[] cipher,string purpose)=>ProtectedData.Unprotect(cipher,Entropy(purpose),DataProtectionScope.CurrentUser);
    public static string Protect(ReadOnlySpan<char> secret,string purpose)
    {
        if(secret.IsEmpty)throw new ArgumentException("Secret must not be empty.",nameof(secret));
        byte[] entropy=Entropy(purpose);
        byte[] plain=new byte[Encoding.UTF8.GetByteCount(secret)];
        try
        {
            Encoding.UTF8.GetBytes(secret,plain);
            return Convert.ToBase64String(ProtectedData.Protect(plain,entropy,DataProtectionScope.CurrentUser));
        }
        finally {CryptographicOperations.ZeroMemory(plain);}
    }
    /// <summary>Returns the plaintext as a char buffer. The caller must clear it (Array.Clear) immediately after use.</summary>
    public static char[] Unprotect(string ciphertext,string purpose)
    {
        ArgumentException.ThrowIfNullOrEmpty(ciphertext);
        byte[] plain=ProtectedData.Unprotect(Convert.FromBase64String(ciphertext),Entropy(purpose),DataProtectionScope.CurrentUser);
        try {return Encoding.UTF8.GetChars(plain);}
        finally {CryptographicOperations.ZeroMemory(plain);}
    }
    static byte[] Entropy(string purpose)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(purpose);
        return SHA256.HashData(Encoding.UTF8.GetBytes("MiniDesk.CredentialVault|"+purpose));
    }
}
