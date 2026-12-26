// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Bridge;

/// <summary>
/// The user-session side of <see cref="UserSessionBridge"/>: runs the channel handlers that need the logged-on user
/// (chat, clipboard, files, shell) with the user's rights and drives the session window. Payloads are passed to and
/// from the service, which encrypts them for the viewers. <paramref name="stills"/> captures the recording's screen
/// stills when the desktop is handled here (Wayland, ADR-0026/0031).
/// </summary>
public sealed class BridgeClient(
    Stream stream, IAgentUserInterface ui, IReadOnlyList<ISessionChannelHandler> handlers, Func<CancellationToken, EncodedFrame?>? stills = null)
    : ISessionContext, IDisposable
{
    private readonly ConcurrentDictionary<int, CancellationTokenSource> _consentQuestions = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _readyViewers = new(StringComparer.Ordinal); // id → server's name
    private int _capturingStill; // 1 while a still is being captured

    /// <inheritdoc />
    public IReadOnlyCollection<string> ReadyViewerIds => _readyViewers.Keys.ToList();

    /// <inheritdoc />
    public string? DisplayNameOf(string viewerId) =>
        _readyViewers.TryGetValue(viewerId, out var name) && name.Length > 0 ? name : null;

    /// <summary>Runs until the service closes the connection (session over) or the token is cancelled.</summary>
    public async Task RunAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var message = await BridgeProtocol.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
                if (message is null)
                {
                    break;
                }

                await HandleAsync(message, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidDataException or EndOfStreamException or FormatException
            or InvalidProtocolBufferException)
        {
            // the service is gone or sent garbage
        }
        finally
        {
            foreach (var viewerId in _readyViewers.Keys)
            {
                NotifyGone(viewerId);
            }

            _readyViewers.Clear();
        }
    }

    /// <inheritdoc />
    public Task SendAsync(string? viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);
        return WriteAsync(BridgeProtocol.Build(BridgeMessageType.Payload, w =>
        {
            w.Write(viewerId ?? string.Empty);
            var bytes = payload.ToByteArray();
            w.Write(bytes.Length);
            w.Write(bytes);
        }), cancellationToken);
    }

    /// <summary>The user clicked "End session".</summary>
    public Task EndSessionAsync(CancellationToken cancellationToken) =>
        WriteAsync(BridgeProtocol.Build(BridgeMessageType.EndSession), cancellationToken);

    public void Dispose() => _writeLock.Dispose();

    private async Task HandleAsync(byte[] message, CancellationToken cancellationToken)
    {
        using var reader = new BinaryReader(new MemoryStream(message));
        switch ((BridgeMessageType)reader.ReadByte())
        {
            case BridgeMessageType.SessionAssigned:
                ui.OnSessionAssigned(BridgeProtocol.ReadString(reader), (ConsentPolicy)reader.ReadInt32());
                break;
            case BridgeMessageType.Status:
                var status = (AgentStatus)reader.ReadInt32();
                var detail = BridgeProtocol.ReadString(reader);
                ui.OnStatusChanged(status, detail.Length == 0 ? null : detail);
                break;
            case BridgeMessageType.Supporters:
                ui.OnSupportersChanged(BridgeProtocol.ReadStrings(reader));
                break;
            case BridgeMessageType.SecurityCode:
                ui.OnSecurityCode(BridgeProtocol.ReadString(reader), BridgeProtocol.ReadString(reader));
                break;
            case BridgeMessageType.ViewerReady:
                var ready = BridgeProtocol.ReadString(reader);

                // The name was added later: a service from before sends none.
                _readyViewers[ready] = reader.BaseStream.Position < reader.BaseStream.Length ? BridgeProtocol.ReadString(reader) : string.Empty;
                foreach (var handler in handlers)
                {
                    await handler.OnViewerReadyAsync(this, ready, cancellationToken).ConfigureAwait(false);
                }

                break;
            case BridgeMessageType.ViewerGone:
                var gone = BridgeProtocol.ReadString(reader);
                if (_readyViewers.TryRemove(gone, out _))
                {
                    NotifyGone(gone);
                }

                break;
            case BridgeMessageType.Payload:
                var viewerId = BridgeProtocol.ReadString(reader);
                var payload = SessionPayload.Parser.ParseFrom(reader.ReadBytes(Math.Clamp(reader.ReadInt32(), 0, BridgeProtocol.MaxMessageSize)));
                foreach (var handler in handlers)
                {
                    await handler.HandleAsync(this, viewerId, payload, cancellationToken).ConfigureAwait(false);
                }

                break;
            case BridgeMessageType.ConsentRequest:
                var id = reader.ReadInt32();
                var prompt = new ConsentPrompt(
                    ServerHost: BridgeProtocol.ReadString(reader),
                    OperatorName: BridgeProtocol.ReadString(reader),
                    SupporterDisplayName: BridgeProtocol.ReadString(reader),
                    Permissions: BridgeProtocol.ReadStrings(reader),
                    Recording: reader.ReadBoolean());
                _ = AnswerConsentAsync(id, prompt, cancellationToken); // never block the read loop on a dialog
                break;
            case BridgeMessageType.StillRequest:
                _ = AnswerStillAsync(reader.ReadInt32(), cancellationToken); // capturing must not block the read loop
                break;
            case BridgeMessageType.Recording:
                ui.OnRecordingChanged(reader.ReadBoolean());
                break;
            case BridgeMessageType.ConsentCancel:
                if (_consentQuestions.TryRemove(reader.ReadInt32(), out var asking))
                {
                    try
                    {
                        asking.Cancel(); // closes the dialog; no answer is sent
                    }
                    catch (ObjectDisposedException)
                    {
                        // answered just now
                    }
                }

                break;
            default:
                break; // unknown messages are ignored (newer service)
        }
    }

    private async Task AnswerConsentAsync(int id, ConsentPrompt prompt, CancellationToken cancellationToken)
    {
        using var asking = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _consentQuestions[id] = asking;
        bool granted;
        try
        {
            granted = await ui.RequestConsentAsync(prompt, asking.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            granted = false;
        }
        catch (Exception)
        {
            // The dialog could not be shown: answer "no" at once instead of leaving the service (and the supporter)
            // waiting for an answer that never comes. The service logs the declined consent.
            granted = false;
        }
        finally
        {
            _consentQuestions.TryRemove(KeyValuePair.Create(id, asking));
        }

        if (asking.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            return; // the service withdrew the question (the viewer left): nobody waits for an answer
        }

        await WriteAsync(BridgeProtocol.Build(BridgeMessageType.ConsentAnswer, w =>
        {
            w.Write(id);
            w.Write(granted);
        }), CancellationToken.None).ConfigureAwait(false);
    }

    private async Task AnswerStillAsync(int id, CancellationToken cancellationToken)
    {
        // One capture at a time: the portal can block a capture far longer than the service waits (2 s), and a
        // request while one is still running would only pile up blocked threads – it gets "no still" at once.
        EncodedFrame? still = null;
        if (stills is { } capture && Interlocked.Exchange(ref _capturingStill, 1) == 0)
        {
            try
            {
                still = await Task.Run(() => capture(cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is OperationCanceledException or InvalidOperationException or IOException)
            {
                // nothing to record right now
            }
            finally
            {
                Volatile.Write(ref _capturingStill, 0);
            }
        }

        await WriteAsync(BridgeProtocol.Build(BridgeMessageType.StillResponse, w =>
        {
            w.Write(id);
            BridgeProtocol.WriteStill(w, still);
        }), CancellationToken.None).ConfigureAwait(false);
    }

    private void NotifyGone(string viewerId)
    {
        foreach (var handler in handlers)
        {
            handler.OnViewerGone(viewerId);
        }
    }

    private async Task WriteAsync(byte[] message, CancellationToken cancellationToken)
    {
        try
        {
            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await BridgeProtocol.WriteAsync(stream, message, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException)
        {
            // the service closed the connection
        }
    }
}
