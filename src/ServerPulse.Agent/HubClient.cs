using System.Net;
using System.Net.Http.Json;

namespace ServerPulse.Agent;

internal static class HubClient
{
    public static HttpClient Create(string apiKey)
    {
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            ConnectTimeout = TimeSpan.FromSeconds(2),
            PooledConnectionLifetime = TimeSpan.FromMinutes(5)
        };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
        client.DefaultRequestHeaders.Add("X-Api-Key", apiKey);
        return client;
    }

    public static async Task<int> CheckAsync(AgentSettings settings, Uri checkUrl)
    {
        using var client = Create(settings.ApiKey);
        var hostname = Environment.MachineName;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, checkUrl) { Content = JsonContent.Create(new { hostname }) };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
            if (response.StatusCode == HttpStatusCode.NoContent)
            {
                Console.WriteLine($"The Hub accepted the API key and hostname '{hostname}'.");
                return 0;
            }

            Console.Error.WriteLine(response.StatusCode switch
            {
                HttpStatusCode.Unauthorized => "The Hub rejected the API key. Check that the Agent and Hub keys match.",
                HttpStatusCode.Forbidden => $"Hostname '{hostname}' is missing from the Hub roster.",
                HttpStatusCode.NotFound => "The Hub check endpoint was not found. Check the Hub URL and upgrade the Hub first.",
                _ => $"The Hub check failed with HTTP {(int)response.StatusCode}."
            });
        }
        catch (HttpRequestException exception)
        {
            Console.Error.WriteLine(exception.HttpRequestError switch
            {
                HttpRequestError.SecureConnectionError => "HTTPS validation failed. Check certificate trust, expiry, and hostname.",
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
