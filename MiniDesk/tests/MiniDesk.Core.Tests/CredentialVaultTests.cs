using System.Security.Cryptography;
using System.Text;
using MiniDesk.Core.Diagnostics;
using MiniDesk.Windows.Security;
using Xunit;
namespace MiniDesk.Core.Tests;
public class CredentialVaultTests
{
    const string Purpose=CredentialVault.RdpPasswordPurpose;
    [Fact] public void DpapiRoundTripRestoresPlaintextAndCiphertextDiffers()
    {
        char[] secret="Test-only p@ss 密码 ✓".ToCharArray();
        string cipher=CredentialVault.Protect(secret,Purpose);
        Assert.DoesNotContain(new string(secret),cipher);
        byte[] raw=Convert.FromBase64String(cipher);
        Assert.NotEqual(Encoding.UTF8.GetBytes(secret),raw);
        Assert.True(raw.AsSpan().IndexOf(Encoding.UTF8.GetBytes("p@ss"))<0,"Plaintext fragment found in ciphertext");
        char[] plain=CredentialVault.Unprotect(cipher,Purpose);
        try {Assert.Equal(secret,plain);}
        finally {Array.Clear(plain);}
    }
    [Fact] public void SamePlaintextProducesDifferentCiphertexts()
        =>Assert.NotEqual(CredentialVault.Protect("same".AsSpan(),Purpose),CredentialVault.Protect("same".AsSpan(),Purpose));
    [Fact] public void PurposeEntropyIsEnforced()
    {
        string cipher=CredentialVault.Protect("value".AsSpan(),Purpose);
        Assert.ThrowsAny<CryptographicException>(()=>CredentialVault.Unprotect(cipher,"MiniDesk/Other-Purpose/v1"));
    }
    [Fact] public void TamperedOrInvalidCiphertextIsRejected()
    {
        byte[] raw=Convert.FromBase64String(CredentialVault.Protect("value".AsSpan(),Purpose));raw[^1]^=0x5A;
        Assert.ThrowsAny<CryptographicException>(()=>CredentialVault.Unprotect(Convert.ToBase64String(raw),Purpose));
        Assert.Throws<FormatException>(()=>CredentialVault.Unprotect("not base64!",Purpose));
        Assert.Throws<ArgumentException>(()=>CredentialVault.Protect(ReadOnlySpan<char>.Empty,Purpose));
    }
    [Fact] public void EncryptedPasswordIsRedactedInDiagnostics()
    {
        string cipher=CredentialVault.Protect("value".AsSpan(),Purpose);
        var redactor=new DiagnosticRedactor();
        string text=redactor.Redact($"profile encryptedPassword={cipher} password: hunter2");
        Assert.DoesNotContain(cipher,text);Assert.DoesNotContain("hunter2",text);
        var node=System.Text.Json.Nodes.JsonNode.Parse($"{{\"connections\":[{{\"encryptedPassword\":\"{cipher}\",\"host\":\"127.0.0.2\"}}]}}");
        var sanitized=redactor.Sanitize(node)!;
        Assert.DoesNotContain(cipher,sanitized.ToJsonString());
        Assert.Equal("<SECRET>",(string?)sanitized["connections"]![0]!["encryptedPassword"]);
        Assert.Equal("127.0.0.2",(string?)sanitized["connections"]![0]!["host"]);
    }
}
