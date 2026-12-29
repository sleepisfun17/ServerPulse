using System.Net;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;

namespace ServerPulse.Hub;

/// <summary>
/// The Hub's own HTTPS certificate. Agents pin its SHA-256 fingerprint instead of trusting a certificate authority,
/// so the certificate is created once and kept: replacing it changes the fingerprint and every Agent must be told.
/// </summary>
internal static class HubCertificate
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(3650);
    private static readonly TimeSpan RenewBefore = TimeSpan.FromDays(30);

    public static string Fingerprint(X509Certificate2 certificate) =>
        Convert.ToHexStringLower(SHA256.HashData(certificate.RawData));

    /// <summary>Loads the certificate at <paramref name="path"/>, creating it when missing or about to expire.</summary>
    public static X509Certificate2 LoadOrCreate(string path, string machineName, TimeProvider clock, ILogger? logger = null)
    {
        if (File.Exists(path))
        {
            // A file that exists but cannot be read is an error, never a reason to mint a new identity silently.
            var existing = X509CertificateLoader.LoadPkcs12FromFile(path, password: null);
            if (existing.NotAfter.ToUniversalTime() - clock.GetUtcNow() > RenewBefore)
                return existing;
            logger?.LogWarning("The Hub certificate expires on {NotAfter:u}; creating a new one. Every Agent needs the new fingerprint.", existing.NotAfter);
            existing.Dispose();

        }
        var pfx = CreatePfx(machineName, clock.GetUtcNow());
        WriteRestricted(path, pfx);
        return X509CertificateLoader.LoadPkcs12(pfx, password: null);
    }

    public static X509Certificate2 Create(string machineName, DateTimeOffset now) =>
        X509CertificateLoader.LoadPkcs12(CreatePfx(machineName, now), password: null);

    private static byte[] CreatePfx(string machineName, DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={machineName}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var names = new SubjectAlternativeNameBuilder();
        // Computer names are not always valid DNS names (for example a trailing hyphen); Agents pin the fingerprint, so skip those.
        try { names.AddDnsName(machineName); }
        catch (ArgumentException) { }
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        names.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var certificate = request.CreateSelfSigned(now.AddMinutes(-5), now + Lifetime);

        return certificate.Export(X509ContentType.Pfx);
    }

    /// <summary>
    /// Writes a file with a secret in it that only SYSTEM, Administrators and the account running the Hub can open. The permissions are part
    /// of the creation: restricting a file afterwards leaves a moment in which someone else can open it and read what is written later.
    /// </summary>
    internal static void WriteRestricted(string path, byte[] content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + ".tmp";
        File.Delete(temporary);
        using (var stream = OperatingSystem.IsWindows()
            ? new FileInfo(temporary).Create(FileMode.CreateNew, FileSystemRights.Write, FileShare.None, 4096, FileOptions.None, Restricted())
            : new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            stream.Write(content);
        File.Move(temporary, path, overwrite: true);
    }

    [SupportedOSPlatform("windows")]
    private static FileSecurity Restricted()
    {
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        var owners = new SecurityIdentifier[]
        {
            new(WellKnownSidType.LocalSystemSid, null),
            new(WellKnownSidType.BuiltinAdministratorsSid, null),
            WindowsIdentity.GetCurrent().User!
        };
        foreach (var sid in owners.Distinct())
            security.AddAccessRule(new FileSystemAccessRule(sid, FileSystemRights.FullControl, AccessControlType.Allow));
        return security;
    }
}
