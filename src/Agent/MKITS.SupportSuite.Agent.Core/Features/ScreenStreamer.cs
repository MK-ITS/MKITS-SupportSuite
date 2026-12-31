// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using System.Security.Cryptography;
using Google.Protobuf;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using WireMonitor = MKITS.SupportSuite.Common.Protocol.V0.Monitor;

namespace MKITS.SupportSuite.Agent.Core.Features;

/// <summary>A monitor in virtual-desktop coordinates.</summary>
public sealed record MonitorDescriptor(uint Id, string Name, int Left, int Top, int Width, int Height, bool Primary);

/// <summary>An encoded screen image.</summary>
public sealed record EncodedFrame(VideoCodec Codec, int Width, int Height, byte[] Data, bool Keyframe);

/// <summary>Platform screen capture + encoding (Windows: GDI/DXGI, Linux: X11/PipeWire, Android: MediaProjection).</summary>
public interface IScreenSource
{
    IReadOnlyList<MonitorDescriptor> GetMonitors();

    /// <summary>Captures and encodes one monitor; <paramref name="quality"/> 1–100. <c>null</c> if capturing is not possible right now (e.g. secure desktop).</summary>
    EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken);

    /// <summary>Video codecs this source can encode as a continuous stream (besides JPEG, which every source supports).</summary>
    IReadOnlyCollection<VideoCodec> StreamCodecs => [];

    /// <summary>
    /// Captures and encodes the next frame of a continuous stream (e.g. H.264): one encoder per <paramref name="streamKey"/>,
    /// frames depend on the previous ones, <paramref name="keyframe"/> forces a self-contained frame. <c>null</c> if
    /// nothing could be captured. A JPEG frame instead: an image the encoder cannot do (e.g. too wide) – viewers draw
    /// it, and the stream continues with a keyframe once encoding works again. The capture stays in the process that
    /// captures (no raw frames cross process borders).
    /// </summary>
    EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken) => null;

    /// <summary>The stream ended (viewer gone, codec changed): its encoder can be released.</summary>
    void ReleaseStream(string streamKey)
    {
    }
}

/// <summary>
/// Streams the screen to every ready viewer with flow control (docs/protocol.md §5): at most
/// <see cref="MaxFramesInFlight"/> unacknowledged frames per viewer, unchanged images are not sent again,
/// frame rate and quality per viewer via <c>QualitySettings</c>, monitor via <c>SelectMonitor</c>.
/// <para>
/// Codec (ADR-0027): JPEG by default (captured once per monitor and quality, shared by viewers); a stream codec such as
/// H.264 when the viewer accepts it and the source can encode it – then each viewer has its own encoder (its frames
/// depend on each other, and viewers are throttled independently), starting with a keyframe and again after a monitor
/// change or a new <c>QualitySettings</c>.
/// </para>
/// </summary>
public sealed class ScreenStreamer : ISessionChannelHandler, IRecordingStillSource, IAsyncDisposable
{
    internal const int MaxFramesInFlight = 3;

    /// <summary>
    /// How long a full window may wait for an acknowledgement before the frames count as lost: without it, a viewer that
    /// failed to acknowledge (a bug, a frame it could not decode) froze the picture for the rest of the session.
    /// Generous, so a slow link with large frames is not flooded.
    /// </summary>
    internal static readonly TimeSpan AckStallTimeout = TimeSpan.FromSeconds(15);

    /// <summary>Largest image sent (in parts); a larger one is skipped.</summary>
    internal const int MaxImageSize = VideoFrameParts.MaxPartSize * VideoFrameParts.MaxParts;
    internal const uint DefaultFps = 10;
    internal const uint MaxFps = 30;

    /// <summary>JPEG quality of recording stills: legible text at a fraction of the viewers' size.</summary>
    private const int RecordingQuality = 50;
    private const int MinRecordingQuality = 10;

    /// <summary>
    /// Largest recording still: the same budget as one part of a video frame, one relay message with room to spare
    /// (a 4K screen at quality 50 can be more).
    /// </summary>
    internal const int MaxStillSize = VideoFrameParts.MaxPartSize;

    /// <summary>How often the monitor layout is compared with what the viewers were told (hot-plug, resolution change).</summary>
    internal static readonly TimeSpan MonitorCheckInterval = TimeSpan.FromSeconds(3);

    private readonly IScreenSource _source;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, ViewerStream> _viewers = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _stop = new();
    private readonly object _loopLock = new();
    private ISessionContext? _context;
    private Task? _loop;
    private int _stillQuality = RecordingQuality; // the recorder's still loop is the only caller of CaptureStill
    private DateTimeOffset _nextMonitorCheck;

    public ScreenStreamer(IScreenSource source, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(source);
        _source = source;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// A JPEG still of the primary monitor for the session recording (ADR-0031), independent of the viewers' streams;
    /// <c>null</c> if the screen cannot be captured right now.
    /// </summary>
    public EncodedFrame? CaptureStill(CancellationToken cancellationToken)
    {
        var monitors = _source.GetMonitors();
        var monitor = monitors.FirstOrDefault(m => m.Primary) ?? (monitors.Count > 0 ? monitors[0] : null);
        if (monitor is null)
        {
            return null;
        }

        // A busy high-resolution screen does not fit at the usual quality: lower it (and keep it lower while the
        // stills stay large, raise it again once they are small), skip the still if even the lowest is too large.
        while (true)
        {
            var quality = _stillQuality;
            var still = _source.Capture(monitor.Id, quality, cancellationToken);
            if (still is null || still.Data.Length <= MaxStillSize)
            {
                if (still is not null && still.Data.Length < MaxStillSize / 4 && quality < RecordingQuality)
                {
                    _stillQuality = Math.Min(RecordingQuality, quality + 10);
                }

                return still;
            }

            if (quality <= MinRecordingQuality)
            {
                return null;
            }

            _stillQuality = Math.Max(MinRecordingQuality, quality / 2);
        }
    }

    public async Task OnViewerReadyAsync(ISessionContext context, string viewerId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var monitors = _source.GetMonitors();
        _viewers[viewerId] = new ViewerStream(Primary(monitors)?.Id ?? 0) { MonitorLayout = Layout(monitors) };
        await context.SendAsync(viewerId, new SessionPayload { MonitorList = ToWire(monitors) }, cancellationToken).ConfigureAwait(false);

        lock (_loopLock)
        {
            _context = context;
            _loop ??= Task.Run(() => RunAsync(_stop.Token), CancellationToken.None);
        }
    }

    public void OnViewerGone(string viewerId)
    {
        if (_viewers.TryRemove(viewerId, out var viewer) && viewer.Codec != VideoCodec.Jpeg)
        {
            _source.ReleaseStream(viewerId);
        }
    }

    /// <summary>The first codec the viewer accepts that the source can stream; JPEG otherwise (internal for tests).</summary>
    internal VideoCodec ChooseCodec(IEnumerable<VideoCodec> accepted)
    {
        var available = _source.StreamCodecs;
        foreach (var codec in accepted)
        {
            if (codec == VideoCodec.Jpeg)
            {
                return VideoCodec.Jpeg;
            }

            if (codec != VideoCodec.Unspecified && available.Contains(codec))
            {
                return codec;
            }
        }

        return VideoCodec.Jpeg;
    }

    public Task HandleAsync(ISessionContext context, string viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(payload);

        if (!_viewers.TryGetValue(viewerId, out var viewer))
        {
            return Task.CompletedTask;
        }

        switch (payload.BodyCase)
        {
            case SessionPayload.BodyOneofCase.FrameAck:
                viewer.Acknowledge(payload.FrameAck.FrameSequence, _timeProvider.GetUtcNow());
                break;
            case SessionPayload.BodyOneofCase.SelectMonitor:
                if (_source.GetMonitors().Any(m => m.Id == payload.SelectMonitor.MonitorId))
                {
                    viewer.MonitorId = payload.SelectMonitor.MonitorId;
                    viewer.ForceNextFrame();
                }

                break;
            case SessionPayload.BodyOneofCase.QualitySettings:
                viewer.Fps = Math.Clamp(payload.QualitySettings.MaxFps == 0 ? DefaultFps : payload.QualitySettings.MaxFps, 1, MaxFps);
                viewer.Quality = payload.QualitySettings.PreferQuality ? 85 : 60;
                viewer.AcceptedCodecs = [.. payload.QualitySettings.Codecs];
                UpdateCodec(viewerId, viewer);
                viewer.ForceNextFrame();
                break;
            default:
                break;
        }

        return Task.CompletedTask;
    }

    private void UpdateCodec(string viewerId, ViewerStream viewer)
    {
        var codec = ChooseCodec(viewer.AcceptedCodecs);
        if (codec != viewer.Codec && viewer.Codec != VideoCodec.Jpeg)
        {
            _source.ReleaseStream(viewerId);
        }

        viewer.Codec = codec;
    }

    private static MonitorDescriptor? Primary(IReadOnlyList<MonitorDescriptor> monitors) =>
        monitors.FirstOrDefault(m => m.Primary) ?? (monitors.Count > 0 ? monitors[0] : null);

    private static string Layout(IReadOnlyList<MonitorDescriptor> monitors) =>
        string.Join(';', monitors.Select(m => FormattableString.Invariant($"{m.Id}:{m.Width}x{m.Height}:{m.Primary}")));

    private static MonitorList ToWire(IReadOnlyList<MonitorDescriptor> monitors)
    {
        var list = new MonitorList();
        list.Monitors.AddRange(monitors.Select(m => new WireMonitor
        {
            Id = m.Id,
            Name = m.Name,
            Width = (uint)m.Width,
            Height = (uint)m.Height,
            Primary = m.Primary,
        }));
        return list;
    }

    /// <summary>
    /// A monitor was plugged in or out, or its resolution changed (also: the screen was locked when a viewer joined and
    /// had no monitors yet). Viewers whose monitor is gone are switched to the primary one – otherwise they would look
    /// at a frozen picture – and every viewer gets the new list.
    /// </summary>
    private async Task CheckMonitorsAsync(ISessionContext context, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (now < _nextMonitorCheck || _viewers.IsEmpty)
        {
            return;
        }

        _nextMonitorCheck = now + MonitorCheckInterval;
        var monitors = _source.GetMonitors();
        var layout = Layout(monitors);
        var primary = Primary(monitors);
        var list = ToWire(monitors);
        foreach (var (viewerId, viewer) in _viewers)
        {
            if (viewer.MonitorLayout == layout)
            {
                continue; // this viewer knows the current layout
            }

            viewer.MonitorLayout = layout;
            if (monitors.Count > 0)
            {
                // A source that had no screen when the viewer joined could not say what it can encode either: without
                // this, the viewer got JPEG for the rest of the session.
                UpdateCodec(viewerId, viewer);
            }

            // Without any monitor there is nothing to switch to: after a UAC prompt or the lock screen the viewer goes on
            // with the monitor it was watching.
            if (monitors.Count > 0 && !monitors.Any(m => m.Id == viewer.MonitorId))
            {
                viewer.MonitorId = primary!.Id;
                if (viewer.Codec != VideoCodec.Jpeg)
                {
                    _source.ReleaseStream(viewerId); // a new encoder for the other monitor
                }
            }

            viewer.ForceNextFrame(); // new size or monitor: the viewer needs a complete picture
            await context.SendAsync(viewerId, new SessionPayload { MonitorList = list }, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>One streaming step for all viewers (the loop calls it on every tick; internal for tests).</summary>
    internal async Task TickAsync(ISessionContext context, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(context);

        var now = _timeProvider.GetUtcNow();
        await CheckMonitorsAsync(context, now, cancellationToken).ConfigureAwait(false);
        var captured = new Dictionary<(uint Monitor, int Quality), EncodedFrame?>();

        foreach (var (viewerId, viewer) in _viewers)
        {
            if (!viewer.IsDue(now) || (viewer.InFlight >= MaxFramesInFlight && !viewer.RecoverIfStalled(now)))
            {
                continue;
            }

            viewer.MarkAttempt(now);

            EncodedFrame? frame;
            if (viewer.Codec != VideoCodec.Jpeg)
            {
                // Own encoder per viewer: every encoded frame must reach this viewer's decoder.
                var keyframe = viewer.TakeForce();
                frame = _source.CaptureStream(viewer.MonitorId, viewerId, viewer.Codec, viewer.Quality, keyframe, cancellationToken);
                if (frame is null)
                {
                    if (keyframe)
                    {
                        viewer.ForceNextFrame(); // still owed
                    }

                    continue;
                }

                // JPEG in place of the stream (an image the encoder cannot do): unchanged images are not sent again, and
                // once encoding works again the stream starts with a keyframe (the viewer's decoder missed it all).
                if (frame.Codec == VideoCodec.Jpeg)
                {
                    var send = viewer.ShouldSend(SHA256.HashData(frame.Data), now);
                    viewer.ForceNextFrame();
                    if (!send)
                    {
                        continue;
                    }
                }
            }
            else
            {
                var key = (viewer.MonitorId, viewer.Quality);
                if (!captured.TryGetValue(key, out frame))
                {
                    frame = _source.Capture(viewer.MonitorId, viewer.Quality, cancellationToken);
                    captured[key] = frame;
                }

                if (frame is null)
                {
                    continue;
                }

                var hash = SHA256.HashData(frame.Data);
                if (!viewer.ShouldSend(hash, now))
                {
                    continue;
                }
            }

            if (frame.Data.Length > MaxImageSize)
            {
                if (viewer.Codec != VideoCodec.Jpeg)
                {
                    viewer.ForceNextFrame(); // the encoder's output was not delivered: the next frame must be a keyframe
                }

                continue;
            }

            var video = new VideoFrame
            {
                MonitorId = viewer.MonitorId,
                Codec = frame.Codec,
                Keyframe = frame.Keyframe,
                TimestampUs = (ulong)(now.ToUnixTimeMilliseconds() * 1000),
                Width = (uint)frame.Width,
                Height = (uint)frame.Height,
                Data = ByteString.CopyFrom(frame.Data),
                FrameSequence = viewer.NextSequence(),
            };

            // A 4K JPEG or a busy keyframe does not fit into one relay message: send it in parts.
            foreach (var part in VideoFrameParts.Split(video))
            {
                await context.SendAsync(viewerId, new SessionPayload { VideoFrame = part }, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        if (_loop is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // stopping
            }
        }

        _stop.Dispose();
    }

    private async Task RunAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(1000.0 / MaxFps), _timeProvider);
        while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
        {
            if (_context is { } context && !_viewers.IsEmpty)
            {
                try
                {
                    await TickAsync(context, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // A failing capture (e.g. display mode change) must not stop the stream; try again next tick.
                }
            }
        }
    }

    private sealed class ViewerStream(uint monitorId)
    {
        private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

        private readonly object _lock = new();
        private ulong _sequence;
        private ulong _acknowledged;
        private byte[]? _lastHash;
        private DateTimeOffset _lastSent;
        private DateTimeOffset _lastAttempt;
        private DateTimeOffset _lastProgress;
        private bool _force = true;

        public uint MonitorId { get; set; } = monitorId;

        /// <summary>The monitor layout this viewer was last told about (<c>MonitorList</c>).</summary>
        public string MonitorLayout { get; set; } = string.Empty;

        public uint Fps { get; set; } = DefaultFps;

        public int Quality { get; set; } = 60;

        public VideoCodec Codec { get; set; } = VideoCodec.Jpeg;

        /// <summary>The codecs the viewer can decode, as it last told (the source may gain or lose support later).</summary>
        public IReadOnlyList<VideoCodec> AcceptedCodecs { get; set; } = [];

        public int InFlight
        {
            get
            {
                lock (_lock)
                {
                    return (int)(_sequence - _acknowledged);
                }
            }
        }

        public bool IsDue(DateTimeOffset now)
        {
            lock (_lock)
            {
                return now - _lastAttempt >= TimeSpan.FromSeconds(1.0 / Fps);
            }
        }

        public void MarkAttempt(DateTimeOffset now)
        {
            lock (_lock)
            {
                _lastAttempt = now;
            }
        }

        /// <summary>Unchanged images are skipped, but re-sent every few seconds (late joiners, lost frames).</summary>
        public bool ShouldSend(byte[] hash, DateTimeOffset now)
        {
            lock (_lock)
            {
                if (!_force && _lastHash is not null && hash.AsSpan().SequenceEqual(_lastHash) && now - _lastSent < RefreshInterval)
                {
                    return false;
                }

                _force = false;
                _lastHash = hash;
                _lastSent = now;
                return true;
            }
        }

        public ulong NextSequence()
        {
            lock (_lock)
            {
                if (_sequence == _acknowledged)
                {
                    _lastProgress = _lastAttempt; // the window starts filling now
                }

                return ++_sequence;
            }
        }

        /// <summary>
        /// A full window without an acknowledgement for <see cref="AckStallTimeout"/>: the frames count as lost, and the
        /// next one is a keyframe (a decoder that missed frames needs one).
        /// </summary>
        public bool RecoverIfStalled(DateTimeOffset now)
        {
            lock (_lock)
            {
                if (now - _lastProgress < AckStallTimeout)
                {
                    return false;
                }

                _acknowledged = _sequence;
                _lastProgress = now;
                _force = true;
                return true;
            }
        }

        public void Acknowledge(ulong sequence, DateTimeOffset now)
        {
            lock (_lock)
            {
                if (sequence <= _sequence && sequence > _acknowledged)
                {
                    _acknowledged = sequence;
                    _lastProgress = now;
                }
            }
        }

        /// <summary>Whether the next frame must be a keyframe (and clears the request).</summary>
        public bool TakeForce()
        {
            lock (_lock)
            {
                var force = _force;
                _force = false;
                return force;
            }
        }

        public void ForceNextFrame()
        {
            lock (_lock)
            {
                _force = true;
            }
        }
    }
}
