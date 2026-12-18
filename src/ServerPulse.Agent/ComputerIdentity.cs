using System.Net;
using System.Net.Sockets;

namespace ServerPulse.Agent;

internal static class ComputerIdentity
{
    /// <summary>
    /// Windows reports at most 15 characters of a computer name through <see cref="Environment.MachineName"/>.
    /// The DNS host name is not shortened, so it carries the name the person typed. Null when it adds nothing.
    /// </summary>
    public static string? FullName()
    {
        try
        {
            return Choose(Environment.MachineName, Dns.GetHostName());
        }
        catch (Exception exception) when (exception is SocketException or InvalidOperationException)
        {
            return null;
        }
    }

    public static string? Choose(string machineName, string? dnsName)
    {
        var name = dnsName?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 255 || name.Any(character => character is < '!' or > '~'))
            return null;
        // A DNS name sometimes carries a domain suffix; the computer name is the first label.
        var firstLabel = name.Split('.')[0];
        return firstLabel.Equals(machineName, StringComparison.OrdinalIgnoreCase) || firstLabel.Length == 0
            ? null : firstLabel.ToUpperInvariant();
    }
}