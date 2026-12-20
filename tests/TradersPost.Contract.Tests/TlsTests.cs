using System;
using System.IO;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Xunit;

namespace TradersPost.Contract.Tests;

public class TlsTests
{
    [Fact]
    public void ACertificateAuthorityOfYourOwnIsTrustedForItsChainsButNotForAWrongHostOrAnotherAuthority()
    {
        using var authority = Authority("CN=Dev CA");
        using var other = Authority("CN=Other CA");
        using var leaf = Leaf("CN=stream.dev.example.test", authority);
        using var stranger = Leaf("CN=stream.dev.example.test", other);
        var pem = Path.GetTempFileName();

        try
        {
            File.WriteAllText(pem, authority.ExportCertificatePem());
            var callback = TradersPostTls.TrustCertificateAuthority(pem);
            var chainError = SslPolicyErrors.RemoteCertificateChainErrors;

            Assert.True(callback(this, leaf, null, SslPolicyErrors.None));
            Assert.True(callback(this, leaf, null, chainError));
            Assert.False(callback(this, stranger, null, chainError));
            Assert.False(callback(this, leaf, null, chainError | SslPolicyErrors.RemoteCertificateNameMismatch));
            Assert.False(callback(this, null, null, chainError));
        }
        finally
        {
            File.Delete(pem);
        }
    }

    [Fact]
    public void AFileWithoutACertificateIsRefused()
    {
        var pem = Path.GetTempFileName();

        try
        {
            File.WriteAllText(pem, "not a certificate");

            Assert.ThrowsAny<Exception>(() => TradersPostTls.TrustCertificateAuthority(pem));
        }
        finally
        {
            File.Delete(pem);
        }
    }

    private static X509Certificate2 Authority(string name)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));

        return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    private static X509Certificate2 Leaf(string name, X509Certificate2 authority)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(name, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        using var signed = request.Create(authority, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(10), RandomNumberGenerator.GetBytes(8));

        return new X509Certificate2(signed.RawData);
    }
}
