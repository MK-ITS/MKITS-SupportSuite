// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Sessions;

namespace MKITS.SupportSuite.Agent.Core.Sessions;

/// <summary>What helps the customer after an error, without downloading the program again.</summary>
public enum CustomerNextStep
{
    None,

    /// <summary>A new code from the supporter.</summary>
    NewCode,

    /// <summary>The same code once more: the server could not be reached.</summary>
    Retry,
}

/// <summary>What an ad-hoc agent needs to join a session.</summary>
public sealed class AgentSessionOptions
{
    /// <summary>Base address of the server, e.g. <c>https://support.example.com</c>. The WebSocket URL is derived from it.</summary>
    public required Uri ServerUri { get; init; }

    /// <summary>Session code (digits; spaces and dashes are ignored).</summary>
    public required string Code { get; init; }

    /// <summary>Shown to the supporter.</summary>
    public required MachineInfo Machine { get; init; }

    /// <summary><c>windows</c>, <c>linux</c> or <c>android</c>.</summary>
    public required string Platform { get; init; }

    /// <summary>Optional features this agent supports (e.g. <c>video.h264</c>, <c>shell.conpty</c>).</summary>
    public IReadOnlyList<string> Capabilities { get; init; } = [];

    /// <summary>Where the agent core logs (7.2); <c>null</c> logs nothing.</summary>
    public Microsoft.Extensions.Logging.ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>How long the agent tries to resume after a connection loss (the server waits 3 minutes by default).</summary>
    public TimeSpan ReconnectWindow { get; init; } = TimeSpan.FromSeconds(175);

    /// <summary>Builds options from the client's file name target (ADR-0019). Always uses TLS.</summary>
    public static AgentSessionOptions FromTarget(AdHocClientTarget target, MachineInfo machine, string platform)
    {
        ArgumentNullException.ThrowIfNull(target);

        var authority = target.Port is { } port ? $"{target.Host}:{port.ToString(CultureInfo.InvariantCulture)}" : target.Host;
        return new AgentSessionOptions
        {
            ServerUri = new Uri($"https://{authority}/"),
            Code = target.Code,
            Machine = machine,
            Platform = platform,
        };
    }

    /// <summary>
    /// Whether only a new code from the supporter helps, which can be entered in the same program (the server is right):
    /// the server refused the code (mistyped, expired, already used), the session ended before the client got in, or it
    /// could not be resumed after a lost connection (<c>AUTH_FAILED</c> for the resume token – e.g. the server was
    /// restarted).
    /// </summary>
    public static bool NeedsNewCode(string? errorCode) =>
        errorCode is ErrorCodes.CodeInvalid or ErrorCodes.CodeExpired or ErrorCodes.CodeUsed or ErrorCodes.SessionEnded or ErrorCodes.AuthFailed;

    /// <summary>
    /// What the customer can do in the same program after the session could not be started or was lost.
    /// <paramref name="wasConnected"/>: the code was accepted before, so it is used up – trying it again cannot help.
    /// </summary>
    public static CustomerNextStep NextStep(string? errorCode, bool wasConnected)
    {
        if (NeedsNewCode(errorCode))
        {
            return CustomerNextStep.NewCode;
        }

        return errorCode is not (ConnectionErrors.ServerUnreachable or ConnectionErrors.CertificateInvalid) ? CustomerNextStep.None
            : wasConnected ? CustomerNextStep.NewCode
            : CustomerNextStep.Retry;
    }

    /// <summary>The same options with another session code.</summary>
    public AgentSessionOptions WithCode(string code) => new()
    {
        ServerUri = ServerUri,
        Code = code,
        Machine = Machine,
        Platform = Platform,
        Capabilities = Capabilities,
        LoggerFactory = LoggerFactory,
        ReconnectWindow = ReconnectWindow,
    };

    /// <summary>The server as the connect dialogs take it: <c>host</c> or <c>host:port</c>.</summary>
    public static string ServerText(Uri server)
    {
        ArgumentNullException.ThrowIfNull(server);
        return server.IsDefaultPort ? server.Host : string.Create(CultureInfo.InvariantCulture, $"{server.Host}:{server.Port}");
    }

    /// <summary><c>wss://host/ws/agent</c> for https, <c>ws://…</c> for http (development only).</summary>
    public Uri AgentEndpoint
    {
        get
        {
            var builder = new UriBuilder(ServerUri)
            {
                Scheme = ServerUri.Scheme == Uri.UriSchemeHttp ? "ws" : "wss",
                Path = "/ws/agent",
                Query = string.Empty,
                Fragment = string.Empty,
            };
            if (ServerUri.IsDefaultPort)
            {
                builder.Port = -1;
            }

            return builder.Uri;
        }
    }
}
