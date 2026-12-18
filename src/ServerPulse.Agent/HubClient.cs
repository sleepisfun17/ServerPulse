using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;

namespace ServerPulse.Agent;

internal static class HubClient
{
    /// <summary>Exit code of <c>--check</c> when the Hub accepted the key but still waits for an administrator to approve this computer.</summary>
    public const int PendingExitCode = 2;

    public static HttpClient Create(string apiKey, byte[]? certificatePin = null)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        if (certificatePin is not null)
        {
            // A pin replaces chain and hostname validation: only the exact certificate the Hub was set up with is accepted.
            handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                certificate is not null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.GetRawCertData()), certificatePin);
        }

        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    public static async Task<int> CheckAsync(AgentSettings settings, Uri checkUrl)
    {
        using var client = Create(settings.ApiKey, settings.CertificatePin);
        var hostname = Environment.MachineName;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, checkUrl) { Content = JsonContent.Create(new { hostname, fullName = ComputerIdentity.FullName(), allowPending = true }) };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                Console.WriteLine($"The Hub accepted the API key and hostname '{hostname}'.");
                return 0;
            }
            if (response.StatusCode == HttpStatusCode.Accepted)
            {
                Console.WriteLine($"The Hub does not list '{hostname}' yet. It is now waiting for approval: sign in to the Hub page and approve it.");
                return PendingExitCode;
            }

            Console.Error.WriteLine(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "The Hub rejected the API key. Check that the Agent and Hub keys match.",
                HttpStatusCode.Forbidden => $"Hostname '{hostname}' is missing from the Hub roster. Approve it on the Hub page, or list it under Hub:Nodes and restart the Hub service.",
                HttpStatusCode.NotFound => "The Hub check endpoint was not found. Check the Hub URL and upgrade the Hub first.",
                _ => $"The Hub check failed with HTTP {(int)response.StatusCode}."
            });
        }
        catch (HttpRequestException exception)
        {
            Console.Error.WriteLine(exception.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => "HTTPS validation failed. Check certificate trust, expiry, and hostname, or that Agent:HubCertificateSha256 matches the Hub certificate.",
                HttpRequestError.NameResolutionError => "The Hub hostname could not be resolved. Check the Hub URL and DNS.",
                _ => "Could not connect to the Hub. Check the Hub URL, listener, and firewall."
            });
        }
        catch (OperationCanceledException)
        {
            Console.Error.WriteLine("The Hub check timed out. Check the Hub URL, listener, and firewall.");
        }

        return 1;
    }
}
