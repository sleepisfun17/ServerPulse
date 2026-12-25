using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ServerPulse.Contracts;

namespace ServerPulse.Tests;

/// <summary>Release manifests signed with a throwaway key that exists only while the tests run.</summary>
internal static class TestRelease
{
    private static readonly RSA Key = RSA.Create(2048);
    private static readonly RSA Other = RSA.Create(2048);

    public static string[] Keys { get; } = [Public(Key)];
    public static string[] OtherKeys { get; } = [Public(Other)];

    public static string Public(RSA key) => Convert.ToBase64String(key.ExportParameters(false).Modulus!);

    public static string Hex(byte[] data) => Convert.ToHexStringLower(SHA256.HashData(data));

    public static ReleaseFile File(string component, string version, byte[] content, string? sha256 = null) =>
        new(component, SignedRelease.FileName(component, version)!, content.Length, sha256 ?? Hex(content));

    public static byte[] Manifest(string version, params ReleaseFile[] files) =>
        JsonSerializer.SerializeToUtf8Bytes(new { product = "ServerPulse", format = 1, version, files, addedLater = "ignored" }, JsonSerializerOptions.Web);

    public static string Sign(byte[] manifest, bool wrongKey = false) =>
        Convert.ToBase64String((wrongKey ? Other : Key).SignData(manifest, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1));

    /// <summary>Changes one digit of the version inside signed bytes.</summary>
    public static byte[] Tamper(byte[] manifest, string from, string to) =>
        Encoding.UTF8.GetBytes(ScriptSandbox.Replace(Encoding.UTF8.GetString(manifest), from, to));
}
