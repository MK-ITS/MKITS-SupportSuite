// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using Microsoft.Extensions.Logging;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Viewer.Core.Logging;

/// <summary>
/// What the viewer core logs. Never secrets: no tickets, keys, security codes or payload contents.
/// </summary>
internal static partial class ViewerLogMessages
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Cannot connect to {Endpoint}")]
    public static partial void ConnectFailed(this ILogger logger, Uri endpoint, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The server refused the connection: {Code}")]
    public static partial void ServerRefused(this ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The connection to {Endpoint} ended before the server answered")]
    public static partial void HandshakeDropped(this ILogger logger, Uri endpoint);

    [LoggerMessage(Level = LogLevel.Information, Message = "Joined session {SessionId}")]
    public static partial void Joined(this ILogger logger, Guid sessionId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Session state {Status}")]
    public static partial void StateChanged(this ILogger logger, SessionStatus status);

    [LoggerMessage(Level = LogLevel.Information, Message = "Key exchange complete")]
    public static partial void KeysEstablished(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Error, Message = "The agent's key exchange is not signed by the enrolled device key; the session plane stays closed")]
    public static partial void DeviceSignatureInvalid(this ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "The agent's key exchange is invalid")]
    public static partial void KeyExchangeFailed(this ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Server error {Code}")]
    public static partial void ServerError(this ILogger logger, string code);

    [LoggerMessage(Level = LogLevel.Information, Message = "Connection closed")]
    public static partial void Closed(this ILogger logger);
}
