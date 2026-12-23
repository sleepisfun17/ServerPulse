using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ServerPulse.Hub;

/// <summary>
/// One string an Agent installer accepts instead of three separate values: the Hub address, the shared key and the
/// certificate fingerprint. It contains the key, so the file is restricted like the certificate.
/// </summary>
internal static class InstallCode
{
    public const string Prefix = "SP1.";

    public static string Create(string url, string key, string fingerprint)
    {
        var json = JsonSerializer.SerializeToUtf8Bytes(new Payload(url, key, fingerprint), InstallCodeJson.Default.Payload);
        return Prefix + Convert.ToBase64String(json).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    public static Payload? Parse(string code)
    {
        if (!code.StartsWith(Prefix, StringComparison.Ordinal))
            return null;
        var text = code[Prefix.Length..].Replace('-', '+').Replace('_', '/');
        text = text.PadRight(text.Length + (4 - text.Length % 4) % 4, '=');
        try
        {
            return JsonSerializer.Deserialize(Encoding.UTF8.GetString(Convert.FromBase64String(text)), InstallCodeJson.Default.Payload);
        }
        catch (Exception exception) when (exception is FormatException or JsonException)
        {
            return null;
        }
    }

    public static void Write(string path, string code)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, []);
        HubCertificate.Restrict(path);
        File.WriteAllText(path, code + "\n");
    }

    public sealed record Payload(
        [property: JsonPropertyName("url")] string Url,
        [property: JsonPropertyName("key")] string Key,
        [property: JsonPropertyName("pin")] string Pin);
}

/// <summary>The code this Hub hands to Agent installers; null when the Hub does not use its own certificate.</summary>
internal sealed class CurrentInstallCode
{
    public volatile string? Value;
}

[JsonSerializable(typeof(InstallCode.Payload))]
internal sealed partial class InstallCodeJson : JsonSerializerContext;
