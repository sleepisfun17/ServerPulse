using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerPulse.Contracts;

/// <summary>One file of a release. Component is Hub, Agent, HubSetup or AgentSetup.</summary>
public sealed record ReleaseFile(string Component, string Name, long Size, string Sha256);

/// <summary>What a signed release consists of. New fields must be optional: older versions have to read later manifests.</summary>
public sealed record ReleaseManifest(string Product, int Format, string Version, ReleaseFile[] Files)
{
    /// <summary>The file for one component, or null unless there is exactly one with the name, size and hash it must have.</summary>
    public ReleaseFile? File(string component)
    {
        var matches = Files.Where(file => file?.Component == component).ToArray();
        return matches is [{ Size: > 0, Sha256.Length: 64 } file] && file.Sha256.All(char.IsAsciiHexDigit) && file.Name == SignedRelease.FileName(component, Version) ? file : null;
    }
}

/// <summary>
/// Reads the manifest of a release, but only when one of the release keys signed exactly these bytes (RSA, SHA-256, PKCS#1 v1.5).
/// The Hub and every Agent check this themselves. Apply-HubUpdate.ps1 and Get-ServerPulse.ps1 do the same in PowerShell.
/// </summary>
public static class SignedRelease
{
    public const int MaxManifestBytes = 64 * 1024;
    public const string ManifestName = "manifest.json";
    public const string SignatureName = "manifest.json.sig";
    private static readonly byte[] Exponent = [1, 0, 1];

    /// <summary>The public keys built into this program.</summary>
    public static IReadOnlyList<string> Keys { get; } = LoadKeys();

    public static string? FileName(string component, string version) => component switch
    {
        "Hub" or "Agent" => $"ServerPulse-{component}-{version}-win-x64.zip",
        "HubSetup" => $"ServerPulse-Hub-Setup-{version}.exe",
        "AgentSetup" => $"ServerPulse-Agent-Setup-{version}.exe",
        _ => null
    };

    /// <summary>Null when the signature is missing or wrong, or when the signed text is not a ServerPulse manifest.</summary>
    public static ReleaseManifest? Open(byte[]? manifest, string? signature, IReadOnlyList<string> keys)
    {
        if (manifest is not { Length: > 0 and <= MaxManifestBytes } || string.IsNullOrWhiteSpace(signature) || signature.Length > 4096)
            return null;
        try
        {
            var signatureBytes = Convert.FromBase64String(signature);
            if (!keys.Any(key => IsSignedBy(key, manifest, signatureBytes)))
                return null;
            var result = JsonSerializer.Deserialize(manifest, ReleaseJson.Default.ReleaseManifest);
            return result is { Product: "ServerPulse", Format: 1, Version: not null, Files: not null } && IsVersion(result.Version) ? result : null;
        }
        catch (Exception exception) when (exception is FormatException or JsonException or CryptographicException)
        {
            return null;
        }
    }

    private static bool IsSignedBy(string key, byte[] manifest, byte[] signature)
    {
        using var rsa = RSA.Create(new RSAParameters { Modulus = Convert.FromBase64String(key), Exponent = Exponent });
        return rsa.VerifyData(manifest, signature, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
    }

    private static bool IsVersion(string text) =>
        text.Split('.') is { Length: 3 } parts && parts.All(part => part.Length is >= 1 and <= 5 && part.All(char.IsAsciiDigit));

    private static string[] LoadKeys()
    {
        using var reader = new StreamReader(typeof(SignedRelease).Assembly.GetManifestResourceStream("ServerPulse.release-keys.txt")!);
        return [.. reader.ReadToEnd().Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Where(line => !line.StartsWith('#'))];
    }
}

[JsonSerializable(typeof(ReleaseManifest))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class ReleaseJson : JsonSerializerContext;
