using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PowerPC.Agent;

/// <summary>
/// Mini autoridad certificante local. El iPhone instala y confía en la CA una sola vez;
/// así la web app corre en HTTPS (service worker / modo offline / tráfico cifrado).
/// La clave de la CA queda solo en %APPDATA%\PowerPC.
/// </summary>
public sealed class Certs
{
    static string CaPfx => Path.Combine(Config.Dir, "ca.pfx");
    static string LeafPfx => Path.Combine(Config.Dir, "server.pfx");

    readonly X509Certificate2 _ca;
    X509Certificate2 _leaf;
    readonly Lock _gate = new();

    public Certs()
    {
        _ca = LoadOrCreateCa();
        _leaf = LoadOrCreateLeaf(_ca);
    }

    public byte[] CaDer => _ca.Export(X509ContentType.Cert);

    public X509Certificate2 Current
    {
        get
        {
            lock (_gate)
            {
                // Si cambió la IP (DHCP) se reemite el certificado del servidor automáticamente.
                if (!CoversCurrentAddresses(_leaf) || _leaf.NotAfter < DateTime.Now.AddDays(14))
                    _leaf = CreateLeaf(_ca);
                return _leaf;
            }
        }
    }

    static X509Certificate2 LoadOrCreateCa()
    {
        if (File.Exists(CaPfx))
        {
            try { return X509CertificateLoader.LoadPkcs12FromFile(CaPfx, null, X509KeyStorageFlags.Exportable); }
            catch { /* se regenera */ }
        }
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN=PowerPC Local CA ({Environment.MachineName})", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        using var ca = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        File.WriteAllBytes(CaPfx, ca.Export(X509ContentType.Pfx));
        if (File.Exists(LeafPfx)) File.Delete(LeafPfx);
        return X509CertificateLoader.LoadPkcs12FromFile(CaPfx, null, X509KeyStorageFlags.Exportable);
    }

    static X509Certificate2 LoadOrCreateLeaf(X509Certificate2 ca)
    {
        if (File.Exists(LeafPfx))
        {
            try
            {
                var leaf = X509CertificateLoader.LoadPkcs12FromFile(LeafPfx, null);
                if (leaf.Issuer == ca.Subject && CoversCurrentAddresses(leaf) && leaf.NotAfter > DateTime.Now.AddDays(14))
                    return leaf;
            }
            catch { /* se regenera */ }
        }
        return CreateLeaf(ca);
    }

    static IEnumerable<string> CurrentNames()
    {
        var host = Environment.MachineName.ToLowerInvariant();
        yield return host;
        yield return host + ".local";
        yield return "localhost";
    }

    static IEnumerable<IPAddress> CurrentIps() =>
        NetInfo.Lan().Select(n => IPAddress.Parse(n.Ip)).Append(IPAddress.Loopback).Distinct();

    static bool CoversCurrentAddresses(X509Certificate2 cert)
    {
        var san = cert.Extensions.OfType<X509SubjectAlternativeNameExtension>().FirstOrDefault();
        if (san == null) return false;
        var ips = san.EnumerateIPAddresses().ToHashSet();
        return CurrentIps().All(ips.Contains);
    }

    static X509Certificate2 CreateLeaf(X509Certificate2 ca)
    {
        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN={Environment.MachineName.ToLowerInvariant()}", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var n in CurrentNames()) san.AddDnsName(n);
        foreach (var ip in CurrentIps()) san.AddIpAddress(ip);
        req.CertificateExtensions.Add(san.Build());
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(
            [new Oid("1.3.6.1.5.5.7.3.1")], false)); // serverAuth
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(ca, true, false));

        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        // iOS exige <= 825 días para certificados TLS
        using var signed = req.Create(ca, DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(800), serial);
        using var withKey = signed.CopyWithPrivateKey(key);
        var pfx = withKey.Export(X509ContentType.Pfx);
        File.WriteAllBytes(LeafPfx, pfx);
        // Recargar desde PFX: SslStream en Windows no acepta claves efímeras.
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }
}
