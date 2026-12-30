// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using System.Text;
using MKITS.SupportSuite.Common.Crypto;

namespace MKITS.SupportSuite.Common.Viewer;

/// <summary>
/// The link that starts the native viewer from the browser (ADR-0032):
/// <c>mkits-viewer://open?server=https%3A%2F%2Fsupport.example.com&amp;session=&lt;id&gt;&amp;ticket=&lt;t&gt;&amp;devicekey=&lt;b64url&gt;&amp;name=&lt;supporter&gt;</c>.
/// The server builds it with a fresh one-time viewer ticket; the viewer parses it. A link can come from anywhere
/// (e-mail, a hostile web page), so parsing is strict and the viewer still asks before it trusts a new server.
/// </summary>
public sealed class ViewerLaunchLink
{
    /// <summary>The URL scheme the native viewer registers for the current user.</summary>
    public const string Scheme = "mkits-viewer";

    /// <summary>The only action so far (the link's host part).</summary>
    public const string OpenAction = "open";

    /// <summary>Longer input is rejected before parsing.</summary>
    public const int MaxLength = 2048;

    internal const int MaxTicketLength = 100;
    internal const int MaxDeviceKeyLength = 512;
    internal const int MaxNameLength = 100;

    /// <summary>Longest time left a link may carry: the server's maximum session duration is at most seven days.</summary>
    internal static readonly TimeSpan MaxEndsIn = TimeSpan.FromDays(7);

    /// <summary>Longest session label (window title).</summary>
    internal const int MaxLabelLength = 60;

    private ViewerLaunchLink(Uri server, Guid sessionId, string ticket, byte[]? deviceKey, string supporterName, TimeSpan? endsIn, string label)
    {
        Server = server;
        SessionId = sessionId;
        Ticket = ticket;
        DeviceKey = deviceKey;
        SupporterName = supporterName;
        EndsIn = endsIn;
        Label = label;
    }

    /// <summary>
    /// What tells this session's window apart from others: the customer label or the computer's name (empty if none).
    /// Shown as text only; it may come from the customer's side.
    /// </summary>
    public string Label { get; }

    /// <summary>
    /// How long the session had left, when the link was made, until the server ends it for its maximum duration
    /// (whole seconds; <c>null</c> from older servers). Relative, so the supporter's clock does not matter.
    /// </summary>
    public TimeSpan? EndsIn { get; }

    /// <summary>The server's origin (<c>https://host[:port]</c>, no path).</summary>
    public Uri Server { get; }

    public Guid SessionId { get; }

    /// <summary>One-time viewer ticket (docs/protocol.md §3); redeemed on the first connection.</summary>
    public string Ticket { get; }

    /// <summary>Permanent devices: the enrolled device key (SPKI) the agent's key exchange must be signed with.</summary>
    public byte[]? DeviceKey { get; }

    /// <summary>
    /// The supporter's display name, used as the author of chat messages (like the browser viewer). Not trusted for
    /// anything else: the customer sees the server's name for the supporter. Empty if the link has none.
    /// </summary>
    public string SupporterName { get; }

    /// <summary>What the user sees when asked whether to trust the server: host, plus the port if it is not the default.</summary>
    public string ServerDisplayName => Server.IsDefaultPort ? Server.IdnHost : $"{Server.IdnHost}:{Server.Port.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>
    /// The web interface's "Open in the desktop viewer" address for this session (<c>https://host/sessions/{id}/app</c>):
    /// opened in the browser after a lost connection, it issues a fresh ticket (the link's ticket is used up) and starts
    /// the desktop viewer again – the browser holds the supporter's sign-in, the desktop viewer does not.
    /// </summary>
    public Uri ReopenUri
    {
        get
        {
            var builder = new UriBuilder(Server)
            {
                Path = $"/sessions/{SessionId:D}/app",
                Query = string.Empty,
                Fragment = string.Empty,
            };
            if (Server.IsDefaultPort)
            {
                builder.Port = -1;
            }

            return builder.Uri;
        }
    }

    /// <summary>The viewer WebSocket: <c>wss://host/ws/viewer</c> (<c>ws://</c> only for loopback development servers).</summary>
    public Uri ViewerEndpoint
    {
        get
        {
            var builder = new UriBuilder(Server)
            {
                Scheme = Server.Scheme == Uri.UriSchemeHttp ? "ws" : "wss",
                Path = "/ws/viewer",
                Query = string.Empty,
                Fragment = string.Empty,
            };
            if (Server.IsDefaultPort)
            {
                builder.Port = -1;
            }

            return builder.Uri;
        }
    }

    /// <summary><c>true</c> if the native viewer can connect to <paramref name="server"/> (https, or http on loopback).</summary>
    public static bool IsSupportedServer(Uri server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return TryGetOrigin(server) is not null;
    }

    /// <summary>
    /// Builds a link (server side). <paramref name="server"/> may contain a path (e.g. a configured public base URL);
    /// only its origin is used. Throws <see cref="ArgumentException"/> for values the viewer would reject.
    /// </summary>
    /// <remarks><paramref name="supporterName"/> is shortened and stripped of control characters, never rejected.</remarks>
    public static ViewerLaunchLink Create(
        Uri server, Guid sessionId, string ticket, byte[]? deviceKey = null, string? supporterName = null, TimeSpan? endsIn = null, string? label = null)
    {
        ArgumentNullException.ThrowIfNull(server);
        ArgumentNullException.ThrowIfNull(ticket);

        var origin = TryGetOrigin(server) ?? throw new ArgumentException("The server must be an https URL (http only for loopback).", nameof(server));
        if (sessionId == Guid.Empty)
        {
            throw new ArgumentException("A session id is required.", nameof(sessionId));
        }

        if (!IsValidTicket(ticket))
        {
            throw new ArgumentException("The ticket is not a valid viewer ticket.", nameof(ticket));
        }

        if (deviceKey is { Length: 0 })
        {
            deviceKey = null;
        }

        if (deviceKey is not null && (deviceKey.Length > MaxDeviceKeyLength || !DeviceSignatures.IsValidDeviceKey(deviceKey)))
        {
            throw new ArgumentException("The device key is not an ECDSA P-256 SubjectPublicKeyInfo.", nameof(deviceKey));
        }

        var name = Clean(supporterName, MaxNameLength);

        if (endsIn is { } left)
        {
            endsIn = TimeSpan.FromSeconds(Math.Clamp(Math.Floor(left.TotalSeconds), 0, MaxEndsIn.TotalSeconds));
        }

        return new ViewerLaunchLink(origin, sessionId, ticket, deviceKey?.ToArray(), name, endsIn, Clean(label, MaxLabelLength).Trim());
    }

    /// <summary>Parses and validates a link; <c>false</c> for anything that is not exactly a well-formed launch link.</summary>
    public static bool TryParse(string? link, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ViewerLaunchLink? result)
    {
        result = null;
        if (string.IsNullOrEmpty(link) || link.Length > MaxLength
            || !Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || !string.Equals(uri.Scheme, Scheme, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(uri.Host, OpenAction, StringComparison.OrdinalIgnoreCase)
            || !string.IsNullOrEmpty(uri.UserInfo)
            || !uri.IsDefaultPort
            || uri.AbsolutePath is not ("" or "/")
            || !string.IsNullOrEmpty(uri.Fragment))
        {
            return false;
        }

        var query = ParseQuery(uri.Query);
        if (query is null
            || !query.TryGetValue("server", out var serverText)
            || !query.TryGetValue("session", out var sessionText)
            || !query.TryGetValue("ticket", out var ticket))
        {
            return false;
        }

        if (!Uri.TryCreate(serverText, UriKind.Absolute, out var serverUri)
            || TryGetOrigin(serverUri) is not { } server
            || serverUri.AbsolutePath is not ("" or "/")
            || !string.IsNullOrEmpty(serverUri.Query)
            || !string.IsNullOrEmpty(serverUri.Fragment)
            || !Guid.TryParseExact(sessionText, "D", out var sessionId)
            || sessionId == Guid.Empty
            || !IsValidTicket(ticket))
        {
            return false;
        }

        byte[]? deviceKey = null;
        if (query.TryGetValue("devicekey", out var deviceKeyText) && deviceKeyText.Length > 0)
        {
            deviceKey = FromBase64Url(deviceKeyText);
            if (deviceKey is null || deviceKey.Length > MaxDeviceKeyLength || !DeviceSignatures.IsValidDeviceKey(deviceKey))
            {
                return false;
            }
        }

        var name = query.TryGetValue("name", out var nameText) ? nameText : string.Empty;
        if (name.Length > MaxNameLength || name.Any(char.IsControl))
        {
            return false;
        }

        TimeSpan? endsIn = null;
        if (query.TryGetValue("endsin", out var endsInText))
        {
            // Digits only, at most seven days in seconds; anything else makes the link malformed.
            if (endsInText.Length is 0 or > 7 || !endsInText.All(char.IsAsciiDigit))
            {
                return false;
            }

            var seconds = int.Parse(endsInText, NumberStyles.None, CultureInfo.InvariantCulture);
            if (seconds > MaxEndsIn.TotalSeconds)
            {
                return false;
            }

            endsIn = TimeSpan.FromSeconds(seconds);
        }

        var label = query.TryGetValue("label", out var labelText) ? labelText : string.Empty;
        if (label.Length > MaxLabelLength || label.Any(char.IsControl))
        {
            return false;
        }

        result = new ViewerLaunchLink(server, sessionId, ticket, deviceKey, name, endsIn, label);
        return true;
    }

    /// <summary>The link as a string (server side: the target of the "open in app" redirect).</summary>
    public override string ToString()
    {
        var link = new StringBuilder();
        link.Append(CultureInfo.InvariantCulture, $"{Scheme}://{OpenAction}?server={Uri.EscapeDataString(Server.GetLeftPart(UriPartial.Authority))}");
        link.Append(CultureInfo.InvariantCulture, $"&session={SessionId:D}&ticket={Uri.EscapeDataString(Ticket)}");
        if (DeviceKey is not null)
        {
            link.Append(CultureInfo.InvariantCulture, $"&devicekey={ToBase64Url(DeviceKey)}");
        }

        if (SupporterName.Length > 0)
        {
            link.Append(CultureInfo.InvariantCulture, $"&name={Uri.EscapeDataString(SupporterName)}");
        }

        if (EndsIn is { } endsIn)
        {
            link.Append(CultureInfo.InvariantCulture, $"&endsin={(long)endsIn.TotalSeconds}");
        }

        if (Label.Length > 0)
        {
            link.Append(CultureInfo.InvariantCulture, $"&label={Uri.EscapeDataString(Label)}");
        }

        return link.ToString();
    }

    /// <summary>Drops control characters and shortens, never cutting a character in half.</summary>
    private static string Clean(string? text, int maxLength)
    {
        var cleaned = new string((text ?? string.Empty).Where(c => !char.IsControl(c)).Take(maxLength).ToArray());
        return cleaned.Length > 0 && char.IsHighSurrogate(cleaned[^1]) ? cleaned[..^1] : cleaned;
    }

    /// <summary>https origin, or http for loopback hosts only (development); <c>null</c> otherwise.</summary>
    private static Uri? TryGetOrigin(Uri server)
    {
        if (!server.IsAbsoluteUri || !string.IsNullOrEmpty(server.UserInfo) || string.IsNullOrEmpty(server.Host))
        {
            return null;
        }

        var secure = server.Scheme == Uri.UriSchemeHttps;
        if (!secure && !(server.Scheme == Uri.UriSchemeHttp && server.IsLoopback))
        {
            return null;
        }

        return new Uri(server.GetLeftPart(UriPartial.Authority) + "/");
    }

    /// <summary>Viewer tickets are base64url (ViewerTicketStore): nothing else is accepted.</summary>
    private static bool IsValidTicket(string ticket) =>
        ticket.Length is > 0 and <= MaxTicketLength && ticket.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    /// <summary>Query parameters; <c>null</c> if a parameter is repeated or malformed (ambiguous links are rejected).</summary>
    private static Dictionary<string, string>? ParseQuery(string query)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var part in query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = part.IndexOf('=', StringComparison.Ordinal);
            if (separator <= 0)
            {
                return null;
            }

            var key = Uri.UnescapeDataString(part[..separator]);
            var value = Uri.UnescapeDataString(part[(separator + 1)..]);
            if (!result.TryAdd(key, value))
            {
                return null;
            }
        }

        return result;
    }

    private static string ToBase64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? FromBase64Url(string text)
    {
        if (text.Length > MaxDeviceKeyLength * 2 || !text.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            return null;
        }

        var base64 = text.Replace('-', '+').Replace('_', '/');
        base64 += (base64.Length % 4) switch
        {
            2 => "==",
            3 => "=",
            0 => string.Empty,
            _ => null,
        };
        try
        {
            return base64.Length % 4 == 0 ? Convert.FromBase64String(base64) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
