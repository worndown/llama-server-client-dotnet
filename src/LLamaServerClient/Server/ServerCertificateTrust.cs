using System.Security.Cryptography.X509Certificates;

namespace LLamaServerClient.Server;

/// <summary>
/// Defines immutable certificate trust scoped to one SDK-owned HTTPS transport.
/// </summary>
public sealed class ServerCertificateTrust
{
    private readonly byte[] certificateData;
    private readonly bool matchLeaf;

    private ServerCertificateTrust(X509Certificate2 certificate, bool matchLeaf)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        this.certificateData = certificate.Export(X509ContentType.Cert);
        this.matchLeaf = matchLeaf;
    }

    /// <summary>
    /// Whether TLS validation must additionally match the presented leaf certificate.
    /// </summary>
    internal bool MatchLeaf => this.matchLeaf;

    /// <summary>
    /// Trusts valid server certificate chains ending at the supplied private certificate authority.
    /// </summary>
    /// <param name="certificate">The public certificate authority certificate.</param>
    /// <returns>A trust policy containing an independent copy of the public certificate.</returns>
    /// <remarks>The caller retains ownership of the certificate. Its private key is never copied.</remarks>
    /// <exception cref="ArgumentNullException">certificate is null.</exception>
    public static ServerCertificateTrust FromCertificateAuthority(X509Certificate2 certificate)
        => new(certificate, matchLeaf: false);

    /// <summary>
    /// Trusts the supplied self-signed server certificate, requiring an exact leaf match and valid TLS identity.
    /// </summary>
    /// <param name="certificate">The public self-signed server certificate.</param>
    /// <returns>A trust policy containing an independent copy of the public certificate.</returns>
    /// <remarks>The caller retains ownership of the certificate. Its private key is never copied.</remarks>
    /// <exception cref="ArgumentNullException">certificate is null.</exception>
    public static ServerCertificateTrust FromSelfSignedCertificate(X509Certificate2 certificate)
        => new(certificate, matchLeaf: true);

    /// <summary>
    /// Creates a public certificate owned by the connection's transport.
    /// </summary>
    internal X509Certificate2 CreateCertificate()
        => X509CertificateLoader.LoadCertificate(this.certificateData);

    /// <summary>
    /// Compares the presented leaf with the captured public certificate.
    /// </summary>
    internal bool Matches(X509Certificate certificate)
        => this.certificateData.AsSpan().SequenceEqual(certificate.GetRawCertData());
}