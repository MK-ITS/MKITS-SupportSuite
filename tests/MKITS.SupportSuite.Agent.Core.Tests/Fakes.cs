// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.Concurrent;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Protocol.V0;

namespace MKITS.SupportSuite.Agent.Core.Tests;

/// <summary>Records what handlers send.</summary>
public sealed class RecordingContext : ISessionContext
{
    public ConcurrentQueue<(string? ViewerId, SessionPayload Payload)> Sent { get; } = new();

    public List<string> Viewers { get; } = ["v1"];

    public IReadOnlyCollection<string> ReadyViewerIds => Viewers;

    public MKITS.SupportSuite.Common.Protocol.ViewerPermissions Permissions { get; set; } = MKITS.SupportSuite.Common.Protocol.ViewerPermissions.All;

    public MKITS.SupportSuite.Common.Protocol.ViewerPermissions PermissionsOf(string viewerId) => Permissions;

    public IReadOnlyCollection<string> ReadyViewerIdsWith(MKITS.SupportSuite.Common.Protocol.ViewerPermissions required) =>
        Permissions.HasFlag(required) ? Viewers : [];

    /// <summary>Server-reported viewer names (<see cref="ISessionContext.DisplayNameOf"/>); empty = unknown.</summary>
    public Dictionary<string, string> DisplayNames { get; } = new(StringComparer.Ordinal);

    public string? DisplayNameOf(string viewerId) => DisplayNames.GetValueOrDefault(viewerId);

    /// <summary>Runs after each payload was recorded (lets a test react, e.g. answer while a file is streamed).</summary>
    public Func<string?, SessionPayload, Task>? AfterSend { get; set; }

    public Task SendAsync(string? viewerId, SessionPayload payload, CancellationToken cancellationToken)
    {
        Sent.Enqueue((viewerId, payload));
        return AfterSend?.Invoke(viewerId, payload) ?? Task.CompletedTask;
    }

    public IReadOnlyList<VideoFrame> Frames(string viewerId) =>
        Sent.Where(s => s.ViewerId == viewerId && s.Payload.BodyCase == SessionPayload.BodyOneofCase.VideoFrame).Select(s => s.Payload.VideoFrame).ToList();
}

public sealed class FakeScreenSource : IScreenSource
{
    public List<MonitorDescriptor> Monitors { get; } =
    [
        new(1, "Primary", 0, 0, 1920, 1080, Primary: true),
        new(2, "Right", 1920, 0, 1280, 1024, Primary: false),
    ];

    /// <summary>Changes the image content (otherwise identical frames are skipped).</summary>
    public byte Content { get; set; } = 1;

    public int Captures { get; private set; }

    public bool Unavailable { get; set; }

    public IReadOnlyList<MonitorDescriptor> GetMonitors() => Monitors;

    public EncodedFrame? Capture(uint monitorId, int quality, CancellationToken cancellationToken)
    {
        Captures++;
        if (Unavailable)
        {
            return null;
        }

        if (Monitors.SingleOrDefault(m => m.Id == monitorId) is not { } monitor)
        {
            return null;
        }

        return Jpeg(monitor, quality);
    }

    private EncodedFrame Jpeg(MonitorDescriptor monitor, int quality)
    {
        if ((ImageSizeForQuality?.Invoke(quality) ?? ImageSize) is { } size and > 0)
        {
            var image = new byte[size];
            image[0] = Content;
            image[^1] = (byte)quality;
            return new EncodedFrame(VideoCodec.Jpeg, monitor.Width, monitor.Height, image, Keyframe: true);
        }

        return new EncodedFrame(VideoCodec.Jpeg, monitor.Width, monitor.Height, [Content, (byte)monitor.Id, (byte)quality], Keyframe: true);
    }

    /// <summary>Size of the JPEG images returned by <see cref="Capture"/> (tiny by default).</summary>
    public int? ImageSize { get; set; }

    /// <summary>Size of the JPEG images by quality (wins over <see cref="ImageSize"/>).</summary>
    public Func<int, int>? ImageSizeForQuality { get; set; }

    /// <summary>Stream codecs to offer (none by default, like a JPEG-only source).</summary>
    public List<VideoCodec> Streams { get; } = [];

    /// <summary>Stream captures: key, monitor, keyframe requested.</summary>
    public List<(string Key, uint Monitor, bool Keyframe)> StreamCaptures { get; } = [];

    public List<string> Released { get; } = [];

    /// <summary>The stream answers with JPEG (an image its encoder cannot do).</summary>
    public bool StreamAsJpeg { get; set; }

    public IReadOnlyCollection<VideoCodec> StreamCodecs => Streams;

    public EncodedFrame? CaptureStream(uint monitorId, string streamKey, VideoCodec codec, int quality, bool keyframe, CancellationToken cancellationToken)
    {
        StreamCaptures.Add((streamKey, monitorId, keyframe));
        if (Unavailable)
        {
            return null;
        }

        if (Monitors.SingleOrDefault(m => m.Id == monitorId) is not { } monitor)
        {
            return null;
        }

        return StreamAsJpeg
            ? Jpeg(monitor, quality)
            : new EncodedFrame(codec, monitor.Width, monitor.Height, [Content, (byte)monitorId], keyframe);
    }

    public void ReleaseStream(string streamKey) => Released.Add(streamKey);
}

public sealed class RecordingInjector : IInputInjector
{
    public List<string> Calls { get; } = [];

    public void MovePointer(int x, int y) => Calls.Add($"move {x},{y}");

    public void SetButton(PointerButtons button, bool down) => Calls.Add($"{button} {(down ? "down" : "up")}");

    public void Wheel(int deltaX, int deltaY) => Calls.Add($"wheel {deltaX},{deltaY}");

    public void Key(string code, bool down) => Calls.Add($"key {code} {(down ? "down" : "up")}");

    public bool RepeatsHeldKeys { get; init; }

    public void Text(string text) => Calls.Add($"text {text}");

    public void Special(SpecialKeyKind kind) => Calls.Add($"special {kind}");

    /// <summary>The next click or key goes to a window that ignores it.</summary>
    public bool Refused { get; set; }

    public bool IsRefused(bool atPointer) => Refused;
}

public sealed class FakeClipboard : IClipboard
{
    public string? Text { get; set; }

    public int Writes { get; private set; }

    /// <summary>Another program holds the clipboard.</summary>
    public bool Locked { get; set; }

    /// <summary>When set, a text is written only once this completes.</summary>
    public Task? Slow { get; set; }

    public int Attempts { get; private set; }

    public bool TryGetText(out string? text)
    {
        text = Locked ? null : Text;
        return !Locked;
    }

    public async Task<bool> SetTextAsync(string text)
    {
        Attempts++;
        await (Slow ?? Task.CompletedTask);
        if (Locked)
        {
            return false;
        }

        Text = text;
        Writes++;
        return true;
    }
}

public sealed class ManualTime(DateTimeOffset start) : TimeProvider
{
    private DateTimeOffset _now = start;
    private TimeSpan _steady = TimeSpan.FromDays(1000);

    public override DateTimeOffset GetUtcNow() => _now;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    public override long GetTimestamp() => _steady.Ticks;

    /// <summary>Time passes.</summary>
    public void Advance(TimeSpan delta)
    {
        _now += delta;
        _steady += delta;
    }

    /// <summary>Only the computer's clock is set: no time passes.</summary>
    public void SetClock(TimeSpan by) => _now += by;

    /// <summary>
    /// Timers never fire: the test drives every tick itself. With the base implementation they were real timers, and
    /// the streamer's own 30 fps loop captured frames between the test's steps (a flaky extra frame).
    /// </summary>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) => new InertTimer();

    private sealed class InertTimer : ITimer
    {
        public bool Change(TimeSpan dueTime, TimeSpan period) => true;

        public void Dispose()
        {
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
