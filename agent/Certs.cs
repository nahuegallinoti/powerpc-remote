using System.Formats.Asn1;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace PowerPC.Agent;

/// <summary>
/// Mini autoridad certificante local. El iPhone instala y confía en la CA una sola vez;
/// así la web app corre en HTTPS (service worker / modo offline / tráfico cifrado).
///
/// Seguridad:
///  - La CA lleva "Name Constraints": solo puede emitir certificados para esta PC y direcciones de redes
///    privadas. Aunque alguien robara su clave, no podría hacerse pasar por un sitio de internet ante el iPhone.
///  - Las claves se guardan cifradas con DPAPI (solo tu usuario de Windows puede descifrarlas).
/// </summary>
public sealed class Certs
{
    static string CaFile => Path.Combine(Config.Dir, "ca.key");
    static string LeafFile => Path.Combine(Config.Dir, "server.key");
    // Formato viejo (sin cifrar y sin restricciones): se borra al migrar
    static readonly string[] Legacy = ["ca.pfx", "server.pfx"];

    const string NameConstraintsOid = "2.5.29.30";
    static readonly byte[] Entropy = "PowerPC.Agent/v2"u8.ToArray();

    readonly X509Certificate2 _ca;
    X509Certificate2 _leaf;
    readonly Lock _gate = new();

    /// <summary>true si en este arranque se creó una CA nueva (el iPhone tiene que volver a instalarla).</summary>
    public bool CaRenewed { get; }

    public Certs()
    {
        (_ca, CaRenewed) = LoadOrCreateCa();
        _leaf = LoadOrCreateLeaf(_ca);
        foreach (var f in Legacy) TryDelete(Path.Combine(Config.Dir, f));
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

    // ------------------------------------------------------------------ almacenamiento cifrado

    static void SaveProtected(string path, byte[] pfx) =>
        File.WriteAllBytes(path, ProtectedData.Protect(pfx, Entropy, DataProtectionScope.CurrentUser));

    static X509Certificate2? LoadProtected(string path, X509KeyStorageFlags flags = X509KeyStorageFlags.DefaultKeySet)
    {
        if (!File.Exists(path)) return null;
        try { return X509CertificateLoader.LoadPkcs12(ProtectedData.Unprotect(File.ReadAllBytes(path), Entropy, DataProtectionScope.CurrentUser), null, flags); }
        catch { return null; }
    }

    static void TryDelete(string path) { try { if (File.Exists(path)) File.Delete(path); } catch { } }

    // ------------------------------------------------------------------ CA

    static (X509Certificate2, bool) LoadOrCreateCa()
    {
        var existing = LoadProtected(CaFile, X509KeyStorageFlags.Exportable);
        // Se reutiliza solo si sus restricciones son exactamente las actuales (si no, se emite una CA nueva).
        var current = BuildNameConstraints().RawData;
        if (existing != null && existing.Extensions.FirstOrDefault(e => e.Oid?.Value == NameConstraintsOid)?.RawData
                .AsSpan().SequenceEqual(current) == true)
            return (existing, false);

        using var key = RSA.Create(2048);
        var req = new CertificateRequest($"CN=PowerPC Local CA ({Environment.MachineName})", key,
            HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        req.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        req.CertificateExtensions.Add(new X509KeyUsageExtension(
            X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        req.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(req.PublicKey, false));
        req.CertificateExtensions.Add(BuildNameConstraints());
        using var ca = req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(10));
        var pfx = ca.Export(X509ContentType.Pfx);
        SaveProtected(CaFile, pfx);
        TryDelete(LeafFile);
        return (X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.Exportable), true);
    }

    /// <summary>
    /// Solo se permiten: el nombre de esta PC, *.local, localhost y rangos de IP privados
    /// (192.168/16, 10/8, 172.16/12 y 127/8).
    /// </summary>
    static X509Extension BuildNameConstraints()
    {
        var dns = new[] { Environment.MachineName.ToLowerInvariant(), "local", "localhost" };
        var ranges = new (byte[] Ip, byte[] Mask)[]
        {
            ([192, 168, 0, 0], [255, 255, 0, 0]),
            ([10, 0, 0, 0], [255, 0, 0, 0]),
            ([172, 16, 0, 0], [255, 240, 0, 0]),
            ([127, 0, 0, 0], [255, 0, 0, 0]),
        };

        var w = new AsnWriter(AsnEncodingRules.DER);
        using (w.PushSequence())                                                   // NameConstraints
        using (w.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))     // permittedSubtrees [0]
        {
            foreach (var d in dns)
                using (w.PushSequence())                                           // GeneralSubtree
                    w.WriteCharacterString(UniversalTagNumber.IA5String, d, new Asn1Tag(TagClass.ContextSpecific, 2)); // dNSName
            foreach (var (ip, mask) in ranges)
                using (w.PushSequence())
                    w.WriteOctetString([.. ip, .. mask], new Asn1Tag(TagClass.ContextSpecific, 7)); // iPAddress
        }
        return new X509Extension(NameConstraintsOid, w.Encode(), critical: true);
    }

    // ------------------------------------------------------------------ certificado del servidor

    static X509Certificate2 LoadOrCreateLeaf(X509Certificate2 ca)
    {
        var leaf = LoadProtected(LeafFile);
        if (leaf != null && leaf.Issuer == ca.Subject && leaf.Extensions.OfType<X509AuthorityKeyIdentifierExtension>()
                .FirstOrDefault()?.KeyIdentifier?.Span.SequenceEqual(
                    ca.Extensions.OfType<X509SubjectKeyIdentifierExtension>().First().SubjectKeyIdentifierBytes.Span) == true
            && CoversCurrentAddresses(leaf) && leaf.NotAfter > DateTime.Now.AddDays(14))
            return leaf;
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
        SaveProtected(LeafFile, pfx);
        // Recargar desde PFX: SslStream en Windows no acepta claves efímeras.
        return X509CertificateLoader.LoadPkcs12(pfx, null);
    }
}
