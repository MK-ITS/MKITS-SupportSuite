// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Logging;

namespace MKITS.SupportSuite.Agent.Core.Logging;

/// <summary>
/// What the agent core logs (7.2): connection, enrollment, sessions, viewers and rejected input. Never secrets:
/// no tokens, session codes, keys, security codes or payload contents.
/// </summary>
internal static partial class AgentLogMessages
{
    [LoggerMessage(Level = LogLevel.Information, Message = "Connected to {Server}")]
    public static partial void Connected(this ILogger logger, string server);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Cannot connect to {Endpoint}")]
    public static partial void ConnectFailed(this ILogger logger, Uri endpoint, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server refused the connection: {Code}")]
    public static partial void ServerRefused(this ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The connection to {Endpoint} ended before the server answered")]
    public static partial void HandshakeDropped(this ILogger logger, Uri endpoint);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Connection lost while sending {Payload}; dropped")]
    public static partial void SendOnLostConnection(this ILogger logger, Common.Protocol.V0.SessionPayload.BodyOneofCase payload);

    [LoggerMessage(Level = LogLevel.Error, Message = "{Handler} failed ({What}); the session goes on")]
    public static partial void HandlerFailed(this ILogger logger, string handler, string what, Exception exception);

    [LoggerMessage(Level = LogLevel.Debug, Message = "{Handler} failed again ({What})")]
    public static partial void HandlerFailedAgain(this ILogger logger, string handler, string what, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The user ended the session, but the server did not confirm it; dropping the connection")]
    public static partial void EndNotConfirmed(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} was ended by the user while the connection was lost; refused")]
    public static partial void EndedSessionRefused(this ILogger logger, string sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connection lost; reconnecting in {Delay}")]
    public static partial void Reconnecting(this ILogger logger, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "The network changed; reconnecting now")]
    public static partial void NetworkChanged(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Another connection of this device took over (is the machine cloned?); reconnecting in {Delay}")]
    public static partial void Superseded(this ILogger logger, TimeSpan delay);

    [LoggerMessage(Level = LogLevel.Information, Message = "Enrolled as device {DeviceId}")]
    public static partial void Enrolled(this ILogger logger, Guid deviceId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Enrollment refused: {Code}")]
    public static partial void EnrollmentRefused(this ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} assigned by {Operator}")]
    public static partial void SessionAssigned(this ILogger logger, string sessionId, string @operator);

    [LoggerMessage(Level = LogLevel.Information, Message = "This session is recorded (server key {KeyId})")]
    public static partial void RecordingStarted(this ILogger logger, string keyId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server's recording key is not usable; the session is not recorded")]
    public static partial void RecordingKeyInvalid(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Information, Message = "Session {SessionId} ended: {Reason}")]
    public static partial void SessionEnded(this ILogger logger, string? sessionId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Supporter {Name} joined with permissions [{Permissions}]")]
    public static partial void ViewerJoined(this ILogger logger, string name, string permissions);

    [LoggerMessage(Level = LogLevel.Information, Message = "Supporter {Name} left")]
    public static partial void ViewerLeft(this ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Information, Message = "Consent for {Name}: {Decision}")]
    public static partial void ConsentAnswered(this ILogger logger, string name, string decision);

    [LoggerMessage(Level = LogLevel.Error, Message = "Asking the customer about {Name} failed: declined")]
    public static partial void ConsentFailed(this ILogger logger, string name, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Key exchange with {Name} failed (invalid key)")]
    public static partial void KeyExchangeFailed(this ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Key exchange with {Name} refused: the customer did not allow this supporter")]
    public static partial void KeyExchangeWithoutConsent(this ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Debug, Message = "End-to-end keys established with {Name}")]
    public static partial void ViewerReady(this ILogger logger, string name);

    [LoggerMessage(Level = LogLevel.Debug, Message = "Dropped a payload from {Name} on channel {Channel}: {Reason}")]
    public static partial void PayloadDropped(this ILogger logger, string name, uint channel, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Not sent: a {Payload} payload of {Size} bytes exceeds the message limit")]
    public static partial void PayloadTooLarge(this ILogger logger, string payload, int size);
}
