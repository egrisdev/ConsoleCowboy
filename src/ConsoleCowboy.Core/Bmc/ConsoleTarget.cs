using ConsoleCowboy.Core.Models;

namespace ConsoleCowboy.Core.Bmc;

/// <summary>
/// The address a console tab is connected to. Fixed for that connect: the saved connection may be edited meanwhile, and
/// its new host must not be mixed up with the old one's certificate, session or login.
/// </summary>
public sealed record ConsoleTarget(string Host, int Port)
{
    public static ConsoleTarget Of(Connection connection) => new(connection.Host.Trim(), connection.Port);

    public Uri BaseUri => ServerConsoleClient.BuildBaseUri(Host, Port);

    /// <summary>For messages: the host, with its port unless that's 443.</summary>
    public string Endpoint => Port == Connection.ConsoleDefaultPort ? Host : $"{Host}:{Port}";

    /// <summary>Exactly this address (scheme, host and port): the only place the login is ever filled in.</summary>
    public bool IsLoginOrigin(string? address) => IsOnHost(address, out var uri) && uri.Scheme == Uri.UriSchemeHttps && uri.Port == BaseUri.Port;

    /// <summary>One of the host's own pages (any port, over https), or the blank page used when reconnecting.</summary>
    public bool IsPage(string? address)
    {
        if (address == "about:blank") return true;
        // blob: addresses made by the page itself (e.g. a saved screenshot) carry its origin: blob:https://host/…
        if (address?.StartsWith("blob:", StringComparison.OrdinalIgnoreCase) == true) address = address[5..];
        return IsOnHost(address, out var uri) && uri.Scheme == Uri.UriSchemeHttps;
    }

    /// <summary>Anything on the host, also its web sockets (wss:).</summary>
    public bool IsSameHost(string? address) => IsOnHost(address, out _);

    /// <summary>Compared the way browsers write hosts: fd00:0:0:0:0:0:0:5 is fd00::5 there, and bücher.example has its xn-- name.</summary>
    private bool IsOnHost(string? address, out Uri uri) =>
        Uri.TryCreate(address, UriKind.Absolute, out uri!) && string.Equals(HostName(uri), HostName(BaseUri), StringComparison.OrdinalIgnoreCase);

    private static string HostName(Uri uri)
    {
        try { return uri.IdnHost; }
        catch (UriFormatException) { return uri.Host; } // no valid xn-- name
    }
}
