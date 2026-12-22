using System.Net;
using StackExchange.Redis;
using Vinette.Api.Security;

namespace Vinette.Api.SharedState;

/// <summary>Whether a connection to Redis is protected enough for the hardened profile (VIN-334).</summary>
internal static class RedisConnectionProtection
{
    /// <summary>What is wrong with the connection to Redis, or null. The connection string holds the password: nothing of it goes into the message.</summary>
    public static string? Problem(string connectionString)
    {
        ConfigurationOptions parsed;
        try
        {
            parsed = ConfigurationOptions.Parse(connectionString);
        }
        catch (ArgumentException)
        {
            return "Redis:ConnectionString cannot be read.";
        }

        var elsewhere = parsed.EndPoints.Any(endpoint => endpoint switch
        {
            DnsEndPoint dns => !TransportSecurityWarnings.IsThisMachine(dns.Host),
            IPEndPoint ip => !IPAddress.IsLoopback(ip.Address),
            _ => false, // a socket file of this machine
        });
        return elsewhere && (!parsed.Ssl || string.IsNullOrEmpty(parsed.Password))
            ? "Redis:ConnectionString reaches another machine without ssl=true and a password: add both."
            : null;
    }
}
