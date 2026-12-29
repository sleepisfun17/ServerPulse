using System.Security.Cryptography;
using System.Text;

namespace ServerPulse.Hub;

/// <summary>
/// The shared <c>Hub:ApiKey</c> plus optional per-node keys under <c>Hub:NodeKeys</c>. A node with its own key accepts only
/// that key, so a leaked shared key cannot impersonate it; every other node still uses the shared key.
/// </summary>
internal sealed class ApiKeys
{
    public const int MinimumLength = 16;
    private readonly byte[] _shared;
    private readonly Dictionary<string, byte[]> _nodes;

    private ApiKeys(byte[] shared, Dictionary<string, byte[]> nodes)
    {
        _shared = shared;
        _nodes = nodes;
    }

    public static ApiKeys Create(string? shared, IReadOnlyDictionary<string, string?> nodeKeys, IReadOnlyCollection<string> roster)
    {
        if (string.IsNullOrWhiteSpace(shared) || HasUnprintable(shared))
            throw new InvalidOperationException("Set Hub:ApiKey or Hub__ApiKey to printable ASCII characters without spaces.");
        if (shared.Length < MinimumLength)
            throw new InvalidOperationException($"Hub:ApiKey must be at least {MinimumLength} characters.");

        var rosterNames = new HashSet<string>(roster, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.Ordinal) { shared };
        var nodes = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var (hostname, key) in nodeKeys)
        {
            if (!rosterNames.Contains(hostname))
                throw new InvalidOperationException($"Hub:NodeKeys:{hostname} is not listed under Hub:Nodes.");
            if (string.IsNullOrWhiteSpace(key) || HasUnprintable(key))
                throw new InvalidOperationException($"Hub:NodeKeys:{hostname} must be printable ASCII characters without spaces.");
            if (key.Length < MinimumLength)
                throw new InvalidOperationException($"Hub:NodeKeys:{hostname} must be at least {MinimumLength} characters.");
            if (!seen.Add(key))
                throw new InvalidOperationException($"Hub:NodeKeys:{hostname} must differ from Hub:ApiKey and every other node key.");
            nodes[hostname] = Hash(key);
        }

        return new ApiKeys(Hash(shared), nodes);
    }

    /// <summary>True when the key is the shared key or any node's key; it does not say which node it may speak for.</summary>
    public bool IsKnown(string candidate)
    {
        var hash = Hash(candidate);
        var match = CryptographicOperations.FixedTimeEquals(_shared, hash);
        foreach (var nodeHash in _nodes.Values)
            match |= CryptographicOperations.FixedTimeEquals(nodeHash, hash);
        return match;
    }

    /// <summary>True when the key may submit data for this hostname. A longer name counts as the computer it is shortened to.</summary>
    public bool Authorizes(string hostname, string candidate) =>
        CryptographicOperations.FixedTimeEquals(_nodes.TryGetValue(ComputerNames.Normalize(hostname), out var own) ? own : _shared, Hash(candidate));

    private static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    private static bool HasUnprintable(string key) => key.Any(character => character is < '!' or > '~');
}
