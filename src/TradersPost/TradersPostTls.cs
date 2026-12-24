#nullable enable

using System;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace TradersPost;

/// <summary>
/// Trust for an API or a stream gateway whose certificate is signed by your own certificate authority (a development stack, a corporate proxy
/// that inspects TLS). Production needs none: the system's trust store is used.
/// </summary>
public static class TradersPostTls
{
    /// <summary>
    /// A certificate check that accepts the certificates signed by the authority (or authorities) in a PEM file, and still refuses a wrong host name, an expired
    /// certificate or any other authority. The same callback is for both transports:
    /// <c>new SocketsHttpHandler { SslOptions = { RemoteCertificateValidationCallback = callback } }</c> for the REST calls (give the <c>HttpClient</c> made from it to
    /// <see cref="TradersPostClientOptions.HttpClient"/>), and <c>StreamOptions.ConfigureWebSocket = socket =&gt; socket.RemoteCertificateValidationCallback = callback</c> for the stream.
    /// </summary>
    /// <param name="pemFile">The path of a PEM file with the certificate of the authority.</param>
    /// <returns>The callback.</returns>
    public static RemoteCertificateValidationCallback TrustCertificateAuthority(string pemFile)
    {
        if (pemFile == null)
        {
            throw new TradersPostInvalidArgumentException("The path of the PEM file is required.", nameof(pemFile));
        }

        var roots = new X509Certificate2Collection();
        roots.ImportFromPemFile(pemFile);

        if (roots.Count == 0)
        {
            throw new TradersPostConfigurationException("The file has no certificate: " + pemFile);
        }

        return (_, certificate, presented, errors) =>
        {
            if (errors == SslPolicyErrors.None)
            {
                return true;
            }

            // Only an untrusted chain may be rescued; a name that does not match, or no certificate, stays refused.
            if (certificate == null || (errors & ~SslPolicyErrors.RemoteCertificateChainErrors) != 0)
            {
                return false;
            }

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.AddRange(roots);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;

            // The intermediates the server sent: they complete the chain, and only the authorities of the file are trusted as its end.
            if (presented != null)
            {
                chain.ChainPolicy.ExtraStore.AddRange(presented.ChainPolicy.ExtraStore);
            }

            return chain.Build(new X509Certificate2(certificate));
        };
    }
}
