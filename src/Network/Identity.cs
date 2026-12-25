using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PcSwitch.Network;

/// <summary>
/// Certificat temporaire d'un PC, créé pour un seul transfert et effacé à la fin.
/// Il ne porte aucun nom : c'est son empreinte, confirmée par le code à 6 chiffres, qui fait foi.
/// </summary>
public sealed class Identity
{
    private Identity(byte[] certificate, byte[] privateKey)
    {
        Certificate = certificate;
        PrivateKey = privateKey;
        Fingerprint = FingerprintOf(certificate);
    }

    /// <summary>Certificat au format DER.</summary>
    public byte[] Certificate { get; }

    /// <summary>Clé privée au format PKCS#8. Ne quitte ce PC sous aucune forme ; enregistrée chiffrée par Windows.</summary>
    public byte[] PrivateKey { get; }

    /// <summary>SHA-256 du certificat.</summary>
    public byte[] Fingerprint { get; }

    public static Identity Create()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=PC Switch", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, critical: true));
        var now = DateTimeOffset.UtcNow;
        // Large marge : l'horloge d'un vieux PC est souvent fausse, et seule l'empreinte est contrôlée.
        using var certificate = request.CreateSelfSigned(now.AddYears(-1), now.AddYears(1));
        return new Identity(certificate.RawData, key.ExportPkcs8PrivateKey());
    }

    public static Identity Restore(byte[] certificate, byte[] privateKey) => new(certificate, privateKey);

    public static byte[] FingerprintOf(byte[] certificate) => SHA256.HashData(certificate);
}
