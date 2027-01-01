extern alias AgentApp;
using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;
using AgentApp::ServerPulse.Agent;
using ServerPulse.Hub;

namespace ServerPulse.Tests;

public sealed class HubCertificateTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("serverpulse-cert-");
    private string CertificatePath => Path.Combine(_directory.FullName, "data", "hub.pfx");

    public void Dispose() => _directory.Delete(recursive: true);

    [Fact]
    public void ReloadingKeepsTheSameFingerprint()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));

        using var first = HubCertificate.LoadOrCreate(CertificatePath, "HUB-PC", clock);
        using var second = HubCertificate.LoadOrCreate(CertificatePath, "HUB-PC", clock);

        Assert.Equal(HubCertificate.Fingerprint(first), HubCertificate.Fingerprint(second));
        Assert.Equal(64, HubCertificate.Fingerprint(first).Length);
        Assert.True(second.HasPrivateKey);
    }

    [Fact]
    public void ASecretFileIsRestrictedAndReplacesWhatWasThere()
    {
        var path = Path.Combine(_directory.FullName, "secret.txt");
        File.WriteAllText(path, "open to everyone");
        // Left behind by a Hub that was stopped while writing, or put there by someone else.
        File.WriteAllText(path + ".tmp", "planted");

        HubCertificate.WriteRestricted(path, "secret"u8.ToArray());

        Assert.Equal("secret", File.ReadAllText(path));
        Assert.Equal(path, Assert.Single(Directory.GetFiles(_directory.FullName)));
        var security = new FileInfo(path).GetAccessControl();
        Assert.True(security.AreAccessRulesProtected);
        var allowed = security.GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>().Select(rule => rule.IdentityReference.Value).Distinct().Order();
        Assert.Equal(new[] { "S-1-5-18", "S-1-5-32-544", WindowsIdentity.GetCurrent().User!.Value }.Order(), allowed);
    }

    [Fact]
    public void CertificateNamesTheMachineAndLoopback()
    {
        using var certificate = HubCertificate.Create("HUB-PC", DateTimeOffset.UtcNow);

        var names = certificate.Extensions.OfType<System.Security.Cryptography.X509Certificates.X509SubjectAlternativeNameExtension>().Single();
        Assert.Contains("HUB-PC", names.EnumerateDnsNames());
        Assert.Contains("localhost", names.EnumerateDnsNames());
        Assert.Contains(IPAddress.Loopback, names.EnumerateIPAddresses());
    }

    [Fact]
    public void AMachineNameThatIsNotADnsNameStillGetsACertificate()
    {
        using var certificate = HubCertificate.Create("Office-", DateTimeOffset.UtcNow);

        Assert.True(certificate.HasPrivateKey);
    }

    [Fact]
    public void AnExpiringCertificateIsReplaced()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.Parse("2026-01-01T00:00:00Z"));
        using var first = HubCertificate.LoadOrCreate(CertificatePath, "HUB-PC", clock);

        clock.Advance(TimeSpan.FromDays(3650 - 10));
        using var renewed = HubCertificate.LoadOrCreate(CertificatePath, "HUB-PC", clock);

        Assert.NotEqual(HubCertificate.Fingerprint(first), HubCertificate.Fingerprint(renewed));
    }

    [Fact]
    public void AnUnreadableCertificateFileIsNeverSilentlyReplaced()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(CertificatePath)!);
        File.WriteAllText(CertificatePath, "not a certificate");

        Assert.ThrowsAny<CryptographicException>(() =>
            HubCertificate.LoadOrCreate(CertificatePath, "HUB-PC", TimeProvider.System));
        Assert.Equal("not a certificate", File.ReadAllText(CertificatePath));
    }

    [Fact]
    public async Task AgentConnectsOnlyWhenThePinMatches()
    {
        using var certificate = HubCertificate.Create("HUB-PC", DateTimeOffset.UtcNow);
        var pin = Convert.FromHexString(HubCertificate.Fingerprint(certificate));
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(certificate)));
        await using var app = builder.Build();
        app.MapPost("/api/agent/check", () => Results.NoContent());
        await app.StartAsync();
        var address = new Uri(app.Urls.First());
        var checkUrl = new Uri(address, "api/agent/check");

        using (var pinned = HubClient.Create("test-key-0123456789", pin))
        using (var response = await pinned.PostAsync(checkUrl, new StringContent("{}")))
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var wrong = (byte[])pin.Clone();
        wrong[0] ^= 0xFF;
        using var wrongPin = HubClient.Create("test-key-0123456789", wrong);
        var rejected = await Assert.ThrowsAsync<HttpRequestException>(() => wrongPin.PostAsync(checkUrl, new StringContent("{}")));
        Assert.Equal(HttpRequestError.SecureConnectionError, rejected.HttpRequestError);

        using var unpinned = HubClient.Create("test-key-0123456789");
        await Assert.ThrowsAsync<HttpRequestException>(() => unpinned.PostAsync(checkUrl, new StringContent("{}")));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0123456789ABCDEF0123456789abcdef0123456789ABCDEF0123456789abcdef")]
    [InlineData("01:23:45:67:89:AB:CD:EF:01:23:45:67:89:ab:cd:ef:01:23:45:67:89:AB:CD:EF:01:23:45:67:89:ab:cd:ef")]
    public void AgentAcceptsValidPins(string pin)
    {
        var settings = new AgentSettings { HubUrl = "https://hub.example", ApiKey = "key", HubCertificateSha256 = pin };

        settings.ValidateAndGetHubEndpoints();

        Assert.Equal(pin.Length == 0 ? null : 32, settings.CertificatePin?.Length);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("zz23456789ABCDEF0123456789abcdef0123456789ABCDEF0123456789abcdef")]
    public void AgentRejectsMalformedPins(string pin)
    {
        var settings = new AgentSettings { HubUrl = "https://hub.example", ApiKey = "key", HubCertificateSha256 = pin };

        Assert.Throws<InvalidOperationException>(() => settings.ValidateAndGetHubEndpoints());
    }
}
