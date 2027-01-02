// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using MKITS.SupportSuite.Common.Files;
using MKITS.SupportSuite.Common.Imaging;
using MKITS.SupportSuite.Common.Protocol;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;
using MKITS.SupportSuite.Common.Viewer;
using MKITS.SupportSuite.Viewer.Core.Display;
using MKITS.SupportSuite.Viewer.Core.Files;
using MKITS.SupportSuite.Viewer.Core.Input;
using MKITS.SupportSuite.Viewer.Core.Sessions;
using RemoteMonitor = MKITS.SupportSuite.Common.Protocol.V0.Monitor;

namespace MKITS.SupportSuite.Viewer.Desktop.Windows;

/// <summary>
/// One remote session: toolbar (status, security code, monitor, quality, special keys, clipboard, files, end), the
/// remote screen with mouse and keyboard, and the chat. The session runs in <see cref="ViewerSession"/>; its events
/// arrive on the receive loop and are posted to the UI thread. Closing the window leaves the session (it keeps running
/// for others).
/// </summary>
internal sealed class SessionWindow : Window, IViewerSessionEvents, IFileTransferUi, IDisposable
{
    private const int MaxChatLines = 500;
    private const int MaxClipboardLength = 1024 * 1024; // as the agent
    private const int MaxDroppedFiles = 10; // each one waits for the customer's answer
    private readonly VideoFrameAssembler _frames = new(); // used by the receive loop only
    private static readonly TimeSpan MoveInterval = TimeSpan.FromMilliseconds(16); // at most ~60 moves per second

    private readonly ViewerLaunchLink _link;
    private readonly ViewerSession _session;
    // Unbounded on purpose: keys, special keys and chat must never be dropped (a lost key-up leaves a key stuck), and
    // the volume is small – pointer moves are already limited to ~60 per second.
    private readonly Channel<SessionPayload> _outgoing = System.Threading.Channels.Channel.CreateUnbounded<SessionPayload>(
        new UnboundedChannelOptions { SingleReader = true });

    // File payloads are handled in order on their own loop: writing to disk never holds up the screen.
    // File payloads in order; null marks a state change (the keys are gone: transfers in progress end there).
    private readonly Channel<SessionPayload?> _filePayloads = System.Threading.Channels.Channel.CreateUnbounded<SessionPayload?>(new UnboundedChannelOptions { SingleReader = true });
    private readonly FileTransfers _files;
    private readonly CancellationTokenSource _closing = new();
    private readonly TextBlock _status = new() { FontWeight = FontWeight.Bold, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _others = new() { VerticalAlignment = VerticalAlignment.Center, IsVisible = false, MaxWidth = 360, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly Button _takeControl = new() { Content = Ui.Get("Viewer_TakeControl"), IsVisible = false };

    /// <summary>Buttons for something not every supporter may do on a device, with the permission it takes.</summary>
    private readonly List<(Control Button, ViewerPermissions Needs)> _restricted = [];
    private readonly TextBlock _securityCode = new() { VerticalAlignment = VerticalAlignment.Center, IsVisible = false };
    private readonly ComboBox _monitors = new() { MinWidth = 180, IsVisible = false };
    private readonly ComboBox _quality = new() { MinWidth = 150 };
    private readonly Panel _stage = new() { Background = Brushes.Black, Focusable = true, ClipToBounds = true };
    private readonly Image _screen = new() { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly ObservableCollection<string> _chatLines = [];
    private readonly TextBox _chatInput = new() { MaxLength = 4000, Watermark = Ui.Get("Viewer_Chat") };
    private readonly Button _end = new() { Content = Ui.Get("Viewer_End"), Background = Brushes.Firebrick, Foreground = Brushes.White };
    private readonly Button _reopen = new() { Content = Ui.Get("Viewer_Reopen"), IsVisible = false };
    private readonly Button _clipboardSend = new() { Content = Ui.Get("Viewer_ClipboardSend") };
    private readonly Button _clipboardCopy = new() { Content = Ui.Get("Viewer_ClipboardCopy"), IsVisible = false };
    private readonly Button _clipboardType = new() { Content = Ui.Get("Viewer_ClipboardType") };
    private readonly Button _fileSend = new() { Content = Ui.Get("Viewer_FileSend") };
    private readonly ToggleButton _fullscreen = new() { Content = Ui.Get("Viewer_Fullscreen") };
    private readonly TextBlock _fileProgress = new() { TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly List<uint> _monitorIds = [];
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly HeldInput _held = new();
    private readonly DispatcherTimer _endConfirm = new() { Interval = TimeSpan.FromSeconds(5) };
    private readonly WheelAccumulator _wheelX = new();
    private readonly WheelAccumulator _wheelY = new();
    private readonly string _baseTitle;
    private Bitmap? _frame;
    private uint _monitorId;
    private bool _streaming;
    private bool _updatingMonitors;

    /// <summary>The customer's computer offers no screen (not shared yet or any more, nobody logged on).</summary>
    private bool _noScreen;
    private bool _inputBlocked;
    private bool _active;
    private ParticipantsView? _participants;
    private SessionPayload? _pendingMove;
    private bool _moveScheduled;
    private TimeSpan _lastMove;
    private int _disposed;
    private WindowState _windowedState = WindowState.Normal;
    private int _unread;
    private string? _remoteClipboard;

    public SessionWindow(ViewerLaunchLink link)
    {
        _link = link;
        _session = new ViewerSession(link, new ClientWebSocketConnector(), this, OperatingSystem.IsWindows() ? "windows" : "linux");
        _files = new FileTransfers(_session.SendAsync, this);

        // Several sessions in several windows: the label (customer note or computer name) comes first.
        _baseTitle = link.Label.Length > 0
            ? link.Label + " – " + Ui.Format("Viewer_Title", link.ServerDisplayName)
            : Ui.Format("Viewer_Title", link.ServerDisplayName);
        Title = _baseTitle;
        Activated += (_, _) =>
        {
            _unread = 0;
            Title = _baseTitle;
        };
        Width = 1280;
        Height = 800;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        _status.Text = Ui.Get("Viewer_Connecting");
        ToolTip.SetTip(_securityCode, Ui.Get("Viewer_SecurityCodeHint"));
        ToolTip.SetTip(_monitors, Ui.Get("Viewer_Monitor"));
        ToolTip.SetTip(_quality, Ui.Get("Viewer_Quality"));
        AutomationProperties.SetName(_stage, Ui.Get("Viewer_ScreenLabel"));
        _quality.ItemsSource = new[] { Ui.Get("Viewer_Quality_Speed"), Ui.Get("Viewer_Quality_Balanced"), Ui.Get("Viewer_Quality_Best") };
        _quality.SelectedIndex = (int)QualityPreset.Balanced;
        _stage.Children.Add(_screen);

        var toolbar = new WrapPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8), ItemSpacing = 8, LineSpacing = 8 };
        toolbar.Children.Add(_status);
        toolbar.Children.Add(_others);
        toolbar.Children.Add(_takeControl);
        toolbar.Children.Add(_securityCode);
        toolbar.Children.Add(_monitors);
        toolbar.Children.Add(_quality);
        toolbar.Children.Add(_fullscreen);
        toolbar.Children.Add(SpecialKeyButton(Ui.Get("Viewer_Key_CtrlAltDel"), SpecialKeyKind.CtrlAltDel));
        toolbar.Children.Add(SpecialKeyButton(Ui.Get("Viewer_Key_Win"), SpecialKeyKind.Win));
        toolbar.Children.Add(SpecialKeyButton(Ui.Get("Viewer_Key_AltTab"), SpecialKeyKind.AltTab));
        toolbar.Children.Add(SpecialKeyButton(Ui.Get("Viewer_Key_PrintScreen"), SpecialKeyKind.PrintScreen));
        toolbar.Children.Add(_clipboardSend);
        toolbar.Children.Add(_clipboardType);
        toolbar.Children.Add(_clipboardCopy);
        toolbar.Children.Add(_fileSend);
        toolbar.Children.Add(_end);
        toolbar.Children.Add(_reopen);
        _restricted.Add((_clipboardSend, ViewerPermissions.Clipboard));
        _restricted.Add((_clipboardType, ViewerPermissions.Control));
        _restricted.Add((_fileSend, ViewerPermissions.Files));

        var send = new Button { Content = Ui.Get("Viewer_ChatSend"), IsDefault = false };
        var chatInputRow = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(send, Dock.Right);
        chatInputRow.Children.Add(send);
        chatInputRow.Children.Add(_chatInput);
        var chatLog = new ListBox { ItemsSource = _chatLines };
        var chat = new DockPanel { Width = 300, Margin = new Thickness(8, 0, 8, 8), LastChildFill = true };
        var chatTitle = new TextBlock { Text = Ui.Get("Viewer_Chat"), FontWeight = FontWeight.Bold, Margin = new Thickness(0, 0, 0, 4) };
        DockPanel.SetDock(chatTitle, Dock.Top);
        DockPanel.SetDock(chatInputRow, Dock.Bottom);
        DockPanel.SetDock(_fileProgress, Dock.Bottom);
        chat.Children.Add(chatTitle);
        chat.Children.Add(chatInputRow);
        chat.Children.Add(_fileProgress);
        chat.Children.Add(chatLog);

        var layout = new DockPanel { LastChildFill = true };
        DockPanel.SetDock(toolbar, Dock.Top);
        DockPanel.SetDock(chat, Dock.Right);
        layout.Children.Add(toolbar);
        layout.Children.Add(chat);
        layout.Children.Add(_stage);
        Content = layout;

        _monitors.SelectionChanged += (_, _) => OnMonitorSelected();
        _quality.SelectionChanged += (_, _) => SendQuality();
        _end.Click += async (_, _) => await EndClickedAsync();
        _endConfirm.Tick += (_, _) => DisarmEnd();
        ScheduleEndWarnings(link.EndsIn);
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, (_, e) =>
            e.DragEffects = e.DataTransfer.Formats.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None);
        AddHandler(DragDrop.DropEvent, async (_, e) => await DropFilesAsync(e));
        _fullscreen.IsCheckedChanged += (_, _) =>
        {
            // Only a click changes the window: when OnPropertyChanged syncs the button (minimized from full screen), the
            // state already is what the button says, and restoring here would undo the minimizing.
            var full = _fullscreen.IsChecked == true;
            if (full != (WindowState == WindowState.FullScreen))
            {
                WindowState = full ? WindowState.FullScreen : _windowedState;
            }

            _stage.Focus();
        };
        ToolTip.SetTip(_takeControl, Ui.Get("Viewer_TakeControlHint"));
        _takeControl.Click += async (_, _) =>
        {
            _stage.Focus();
            await _session.TakeControlAsync(CancellationToken.None);
        };
        _reopen.Click += async (_, _) => await ReopenAsync();
        send.Click += (_, _) => SendChat();
        _clipboardSend.Click += async (_, _) => await SendClipboardAsync();
        _clipboardType.Click += async (_, _) => await TypeClipboardAsync();
        ToolTip.SetTip(_clipboardType, Ui.Get("Viewer_ClipboardTypeHint"));
        _clipboardCopy.Click += async (_, _) => await CopyRemoteClipboardAsync();
        _fileSend.Click += async (_, _) => await SendFileAsync();
        _chatInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                SendChat();
                e.Handled = true;
            }
        };

        _stage.PointerPressed += (_, e) =>
        {
            _stage.Focus();
            FlushMove(); // a queued move must not arrive after this press or release
            SendPointer(e, 0, 0);
            e.Handled = true;
        };
        _stage.PointerReleased += (_, e) =>
        {
            FlushMove(); // a queued move with the button still down would otherwise press it again
            SendPointer(e, 0, 0);
            e.Handled = true;
        };
        _stage.PointerMoved += (_, e) => QueueMove(e);
        _stage.PointerWheelChanged += (_, e) =>
        {
            FlushMove();
            // Avalonia: Delta.Y > 0 scrolls up (as the protocol), Delta.X > 0 scrolls left (the protocol: right).
            var wheelX = _wheelX.Take(-e.Delta.X);
            var wheelY = _wheelY.Take(e.Delta.Y);
            if (wheelX != 0 || wheelY != 0)
            {
                SendPointer(e, wheelX, wheelY);
            }

            e.Handled = true;
        };
        _stage.KeyDown += (_, e) => SendKey(e, down: true);
        _stage.KeyUp += (_, e) => SendKey(e, down: false);

        // Releases that will never arrive: focus moved elsewhere, or the pointer capture was taken away.
        _stage.LostFocus += (_, _) => ReleaseHeld(keys: true);
        Deactivated += (_, _) => ReleaseHeld(keys: true);
        _stage.PointerCaptureLost += (_, _) => ReleaseHeld(keys: false);

        Opened += async (_, _) => await RunAsync();
        Closed += (_, _) => Dispose();
    }

    // ------------------------------------------------------------------ IViewerSessionEvents (receive loop)

    public void OnStatusChanged(SessionStatus status, string? endReason)
    {
        _filePayloads.Writer.TryWrite(null); // every state change drops the keys (ViewerSession)
        Dispatcher.UIThread.Post(() => ShowStatus(status, endReason));
    }

    public void OnReconnecting()
    {
        _filePayloads.Writer.TryWrite(null);
        Dispatcher.UIThread.Post(() =>
        {
            ForgetKeys();
            ShowParticipants(null); // announced anew
            _status.Text = Ui.Get("Viewer_Reconnecting");
        });
    }

    /// <summary>What belongs to the keys of the connection: announced anew with the next ones.</summary>
    private void ForgetKeys()
    {
        _active = false;
        _noScreen = false;
        _inputBlocked = false;
        _streaming = false; // starts again after the next key exchange
        _securityCode.IsVisible = false;
    }

    private void ShowStatus(SessionStatus status, string? endReason)
    {
        _active = status == SessionStatus.Active;
        _status.Text = status == SessionStatus.Ended
            ? Ui.Format("Viewer_StatusEnded", Ui.ForEndReason(endReason ?? "ended"))
            : status == SessionStatus.Active ? ActiveStatus() : Ui.Get("Viewer_Status_" + WireName(status));
        if (status != SessionStatus.Active)
        {
            ForgetKeys();
        }
    }

    private string ActiveStatus()
    {
        if (_noScreen)
        {
            return Ui.Get("Viewer_NoScreen");
        }

        return _participants switch
        {
            { HasControl: false, CanTakeControl: false } => Ui.Get("Viewer_ViewOnly"),
            { HasControl: false, Controller: { } controller } => Ui.Format("Viewer_Watching", NameOf(controller)),
            { HasControl: false } => Ui.Get("Viewer_Status_ACTIVE"),
            _ => Ui.Get(_inputBlocked ? "Viewer_InputBlocked" : "Viewer_Status_ACTIVE"),
        };
    }

    private static string NameOf(OtherViewer viewer) => viewer.SameUser ? Ui.Get("Viewer_OwnOtherWindow") : viewer.Name;

    public void OnParticipantsChanged(ParticipantsView participants) => Dispatcher.UIThread.Post(() =>
    {
        ShowParticipants(participants);
        if (_active)
        {
            _status.Text = ActiveStatus();
        }

        if (participants.TakenOverBy is { } other)
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Format("Viewer_ControlTaken", NameOf(other)));
        }
    });

    private void ShowParticipants(ParticipantsView? participants)
    {
        _participants = participants;
        _takeControl.IsVisible = participants is { CanTakeControl: true };
        _others.IsVisible = participants is { Others.Count: > 0 };
        _others.Text = participants is null ? string.Empty : Ui.Format("Viewer_Others", string.Join(", ", participants.Others.Select(NameOf)));
        ToolTip.SetTip(_others, _others.Text);
        foreach (var (button, needs) in _restricted)
        {
            button.IsVisible = participants is null || participants.Permissions.HasFlag(needs);
        }
    }

    public void OnReady(string securityCode) => Dispatcher.UIThread.Post(() =>
    {
        _securityCode.Text = Ui.Format("Viewer_SecurityCode", securityCode);
        _securityCode.IsVisible = true;
        _streaming = true;
        SendQuality(); // starts the stream (JPEG; ADR-0032) and asks for a keyframe
    });

    public void OnPayload(SessionPayload payload)
    {
        switch (payload.BodyCase)
        {
            case SessionPayload.BodyOneofCase.VideoFrame:
                if (_frames.Add(payload.VideoFrame) is { } frame) // large frames arrive in parts
                {
                    ShowFrame(frame);
                }

                break;
            case SessionPayload.BodyOneofCase.MonitorList:
                var monitors = payload.MonitorList.Monitors.ToList();
                Dispatcher.UIThread.Post(() => ShowMonitors(monitors));
                break;
            case SessionPayload.BodyOneofCase.InputStatus:
                var blocked = payload.InputStatus.Blocked;
                Dispatcher.UIThread.Post(() =>
                {
                    _inputBlocked = blocked;
                    _status.Text = ActiveStatus();
                });
                break;
            case SessionPayload.BodyOneofCase.ChatMessage:
                var message = payload.ChatMessage;
                Dispatcher.UIThread.Post(() =>
                {
                    // A colleague's message to the customer, passed on by the agent, or the customer's own.
                    var author = Truncate(message.Author, 100);
                    AddChatLine(message.FromSupporter ? Ui.Format("Viewer_ChatSupporter", author) : author, Truncate(message.Text, 4000));
                    NoteUnread();
                });
                break;
            case SessionPayload.BodyOneofCase.ChatNotShown:
                Dispatcher.UIThread.Post(() => AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_ChatNotShown")));
                break;
            case SessionPayload.BodyOneofCase.ClipboardText:
                var text = payload.ClipboardText.Text;
                if (text.Length <= MaxClipboardLength)
                {
                    Dispatcher.UIThread.Post(() => OnRemoteClipboard(text));
                }

                break;
            case SessionPayload.BodyOneofCase.FileOffer or SessionPayload.BodyOneofCase.FileDecision or SessionPayload.BodyOneofCase.FileChunk
                or SessionPayload.BodyOneofCase.FileComplete or SessionPayload.BodyOneofCase.FileCancel or SessionPayload.BodyOneofCase.FileAck:
                _filePayloads.Writer.TryWrite(payload);
                break;
            default:
                break; // shells stay in the browser viewer (ADR-0032)
        }
    }

    public void OnError(string code) => Dispatcher.UIThread.Post(() => _status.Text = Ui.ForError(code));

    // ------------------------------------------------------------------ session

    private async Task RunAsync()
    {
        var sender = SendLoopAsync();
        var files = FileLoopAsync();
        var result = await _session.RunAsync(_closing.Token);
        _outgoing.Writer.TryComplete();
        _filePayloads.Writer.TryComplete();
        await sender;
        await files;
        _files.Dispose(); // the session is over: partly received files are deleted

        if (_closing.IsCancellationRequested)
        {
            return;
        }

        _streaming = false;
        _active = false;
        ShowParticipants(null);
        _status.Text = result.ErrorCode is { } error
            ? Ui.ForError(error)
            : Ui.Format("Viewer_StatusEnded", Ui.ForEndReason(result.EndReason ?? "ended"));
        _securityCode.IsVisible = false;
        DisarmEnd();
        _end.IsEnabled = false;
        _fileSend.IsEnabled = false;
        _clipboardSend.IsEnabled = false;

        // Lost, unreachable or the link expired (not ended, not denied): offer to open it anew with a fresh ticket.
        _reopen.IsVisible = ViewerErrors.OffersReopen(result.ErrorCode);
    }

    /// <summary>
    /// Opens the session's "Open in the desktop viewer" address in the browser, which holds the supporter's sign-in:
    /// the server checks access again, issues a fresh ticket and starts a new viewer window; this one closes.
    /// </summary>
    private async Task ReopenAsync()
    {
        bool launched;
        try
        {
            launched = await Launcher.LaunchUriAsync(_link.ReopenUri);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or PlatformNotSupportedException)
        {
            launched = false; // no default browser, launcher not available …
        }

        if (launched)
        {
            Close();
            return;
        }

        // Keep the window: the supporter can open the address by hand.
        _status.Text = Ui.Format("Viewer_ReopenFailed", _link.ReopenUri.AbsoluteUri);
    }

    /// <summary>
    /// Called when the window is closed: stops sending and leaves the session (it keeps running for others). The
    /// connection and the keys are released in the background.
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _closing.Cancel();
        _outgoing.Writer.TryComplete();
        _filePayloads.Writer.TryComplete();
        _files.Dispose();
        _screen.Source = null;
        _frame?.Dispose();
        _frame = null;
        _ = ReleaseSessionAsync();
    }

    private async Task ReleaseSessionAsync()
    {
        await _session.DisposeAsync();
        _closing.Dispose();
    }

    /// <summary>Sends queued payloads one at a time, in order (input events must not overtake each other).</summary>
    private async Task SendLoopAsync()
    {
        try
        {
            await foreach (var payload in _outgoing.Reader.ReadAllAsync(_closing.Token))
            {
                await _session.SendAsync(payload, _closing.Token);
            }
        }
        catch (OperationCanceledException)
        {
            // window closed
        }
        catch (ObjectDisposedException)
        {
            // session disposed while sending
        }
    }

    private async Task FileLoopAsync()
    {
        try
        {
            await foreach (var payload in _filePayloads.Reader.ReadAllAsync(_closing.Token))
            {
                if (payload is null)
                {
                    _files.Reset();
                }
                else
                {
                    await _files.HandleAsync(payload, _closing.Token);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // window closed
        }
        catch (ObjectDisposedException)
        {
            // session disposed while answering
        }
    }

    private void Send(SessionPayload payload)
    {
        if (_session.IsReady)
        {
            _outgoing.Writer.TryWrite(payload);
        }
    }

    // ------------------------------------------------------------------ display

    private void ShowFrame(VideoFrame frame)
    {
        Bitmap? bitmap = null;
        try
        {
            // Only JPEG is announced so far; anything else is dropped (but acknowledged below, or the agent stops
            // sending). The size is checked before decoding: a small frame can declare a huge image (see JpegHeader).
            if (frame.Codec == VideoCodec.Jpeg && JpegHeader.IsAcceptable(frame.Data.Span))
            {
                using var stream = new MemoryStream(frame.Data.ToByteArray(), writable: false);
                bitmap = new Bitmap(stream);
            }
        }
#pragma warning disable CA1031 // hostile input: whatever the decoder throws for a broken image, the frame is dropped
        catch (Exception)
#pragma warning restore CA1031
        {
            bitmap?.Dispose();
            bitmap = null;
        }

        var sequence = frame.FrameSequence;
        Dispatcher.UIThread.Post(() =>
        {
            if (bitmap is not null)
            {
                var previous = _frame;
                _frame = bitmap;
                _screen.Source = bitmap;
                previous?.Dispose();
            }

            // Flow control: the agent keeps only a few frames in flight until they are acknowledged.
            Send(new SessionPayload { FrameAck = new FrameAck { FrameSequence = sequence } });
        });
    }

    private void ShowMonitors(List<RemoteMonitor> monitors)
    {
        _updatingMonitors = true;
        try
        {
            _monitorIds.Clear();
            _monitorIds.AddRange(monitors.Select(m => m.Id));
            _monitors.ItemsSource = monitors.Select(m => Ui.Format(
                "Viewer_MonitorItem",
                m.Primary ? $"{Truncate(m.Name, 60)} – {Ui.Get("Viewer_Primary")}" : Truncate(m.Name, 60),
                m.Width.ToString(CultureInfo.CurrentCulture),
                m.Height.ToString(CultureInfo.CurrentCulture))).ToList();
            // Without any monitor (UAC prompt, lock screen) the agent goes on with the current one afterwards.
            if (monitors.Count > 0 && !_monitorIds.Contains(_monitorId))
            {
                _monitorId = (monitors.FirstOrDefault(m => m.Primary) ?? monitors.FirstOrDefault())?.Id ?? 0;
            }

            _monitors.SelectedIndex = _monitorIds.IndexOf(_monitorId);
            _monitors.IsVisible = monitors.Count > 1;
        }
        finally
        {
            _updatingMonitors = false;
        }

        if (_noScreen != (monitors.Count == 0))
        {
            _noScreen = monitors.Count == 0;
            _status.Text = ActiveStatus();
            if (_noScreen)
            {
                // The last picture would look like a screen on which nothing happens.
                _screen.Source = null;
                _frame?.Dispose();
                _frame = null;
            }
        }
    }

    private void OnMonitorSelected()
    {
        if (_updatingMonitors || _monitors.SelectedIndex < 0 || _monitors.SelectedIndex >= _monitorIds.Count)
        {
            return;
        }

        _monitorId = _monitorIds[_monitors.SelectedIndex];
        Send(new SessionPayload { SelectMonitor = new SelectMonitor { MonitorId = _monitorId } });
    }

    private void SendQuality()
    {
        if (_streaming)
        {
            var preset = (QualityPreset)Math.Clamp(_quality.SelectedIndex, 0, (int)QualityPreset.Best);
            Send(new SessionPayload { QualitySettings = QualityPresets.For(preset, background: WindowState == WindowState.Minimized) });
        }
    }

    // ------------------------------------------------------------------ input

    /// <summary>
    /// Counts chat messages and offered files that arrive while the window is in the background in its title
    /// ("(2) MKITS Viewer – …", shown in the taskbar), until the window is activated again – as the browser viewer's tab.
    /// </summary>
    private void NoteUnread()
    {
        if (IsActive)
        {
            return;
        }

        _unread++;
        Title = "(" + _unread.ToString(CultureInfo.CurrentCulture) + ") " + _baseTitle;
    }

    /// <summary>Keeps the full screen button in step when the window leaves full screen another way (the window manager).</summary>
    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == WindowStateProperty)
        {
            var state = change.GetNewValue<WindowState>();
            if (state != WindowState.FullScreen)
            {
                _windowedState = state == WindowState.Minimized ? _windowedState : state;
            }

            _fullscreen.IsChecked = state == WindowState.FullScreen;
            if ((state == WindowState.Minimized) != (change.GetOldValue<WindowState>() == WindowState.Minimized))
            {
                SendQuality(); // minimized: a frame a second; restored: the full rate and a fresh keyframe
            }
        }
    }

    /// <summary>
    /// Ending a session ends it for the customer too, and an ad-hoc code cannot be used again: the first click asks
    /// (the button shows "Really end?"), a second one within five seconds ends it – as in the browser viewer.
    /// </summary>
    private async Task EndClickedAsync()
    {
        if (!_endConfirm.IsEnabled)
        {
            _end.Content = Ui.Get(_participants?.Others.Any(o => !o.SameUser) == true ? "Viewer_EndConfirmAll" : "Viewer_EndConfirm");
            _endConfirm.Start();
            return;
        }

        DisarmEnd();
        await _session.EndAsync(_closing.Token);
    }

    private void DisarmEnd()
    {
        _endConfirm.Stop();
        _end.Content = Ui.Get("Viewer_End");
    }

    private void SendPointer(PointerEventArgs e, int wheelX, int wheelY) => Send(PointerPayload(e, wheelX, wheelY));

    private SessionPayload PointerPayload(PointerEventArgs e, int wheelX, int wheelY)
    {
        var position = e.GetPosition(_stage);
        var image = _frame?.PixelSize ?? default;
        var box = InputMapping.ContentBox(_stage.Bounds.Width, _stage.Bounds.Height, image.Width, image.Height);
        var (x, y) = InputMapping.Normalize(position.X - box.Left, position.Y - box.Top, box.Width, box.Height);
        var buttons = e.GetCurrentPoint(_stage).Properties;
        var mask = InputMapping.ButtonMask(
            buttons.IsLeftButtonPressed, buttons.IsRightButtonPressed, buttons.IsMiddleButtonPressed,
            buttons.IsXButton1Pressed, buttons.IsXButton2Pressed);
        _held.Mouse(x, y, mask);
        return new SessionPayload
        {
            PointerEvent = new PointerEvent
            {
                MonitorId = _monitorId,
                X = x,
                Y = y,
                Buttons = mask,
                WheelX = wheelX,
                WheelY = wheelY,
            },
        };
    }

    /// <summary>At most one move per <see cref="MoveInterval"/>; the last position always goes out.</summary>
    private void QueueMove(PointerEventArgs e)
    {
        _pendingMove = PointerPayload(e, 0, 0);
        if (_clock.Elapsed - _lastMove >= MoveInterval)
        {
            FlushMove();
        }
        else if (!_moveScheduled)
        {
            _moveScheduled = true;
            DispatcherTimer.RunOnce(() =>
            {
                _moveScheduled = false;
                FlushMove();
            }, MoveInterval);
        }
    }

    private void FlushMove()
    {
        if (_pendingMove is { } move)
        {
            _pendingMove = null;
            _lastMove = _clock.Elapsed;
            Send(move);
        }
    }

    private void SendKey(KeyEventArgs e, bool down)
    {
        if (InputMapping.KeyCode(e.PhysicalKey.ToString()) is not { } code)
        {
            return;
        }

        _held.Key(code, down);
        var modifiers = e.KeyModifiers;
        Send(new SessionPayload
        {
            KeyEvent = new KeyEvent
            {
                Code = code,
                Key = e.KeySymbol ?? string.Empty,
                Down = down,
                Modifiers = InputMapping.ModifierBits(
                    modifiers.HasFlag(KeyModifiers.Shift), modifiers.HasFlag(KeyModifiers.Control),
                    modifiers.HasFlag(KeyModifiers.Alt), modifiers.HasFlag(KeyModifiers.Meta)),
            },
        });
        e.Handled = true; // Tab, arrows, Alt+… go to the remote computer, not to this window
    }

    /// <summary>Sends a release for every button and, with <paramref name="keys"/>, every key still pressed (see <see cref="HeldInput"/>).</summary>
    private void ReleaseHeld(bool keys)
    {
        var release = _held.Release(keys);
        foreach (var code in release.Keys)
        {
            Send(new SessionPayload { KeyEvent = new KeyEvent { Code = code, Down = false } });
        }

        FlushMove(); // a queued move goes out first, never after the release
        if (release.ReleaseAt is { } position)
        {
            Send(new SessionPayload
            {
                PointerEvent = new PointerEvent { MonitorId = _monitorId, X = position.X, Y = position.Y },
            });
        }
    }

    private Button SpecialKeyButton(string label, SpecialKeyKind kind)
    {
        var button = new Button { Content = label };
        button.Click += (_, _) =>
        {
            Send(new SessionPayload { SpecialKey = new SpecialKey { Kind = kind } });
            _stage.Focus(); // left on the button, the next Enter or Space would press it again
        };
        _restricted.Add((button, ViewerPermissions.Control));
        return button;
    }

    // ------------------------------------------------------------------ chat

    private void SendChat()
    {
        var text = _chatInput.Text?.Trim();
        if (string.IsNullOrEmpty(text) || !IsConnected())
        {
            return; // the text stays in the field for later
        }

        Send(new SessionPayload
        {
            ChatMessage = new ChatMessage { Author = _link.SupporterName, Text = text, TimestampMs = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() },
        });
        AddChatLine(Ui.Get("Viewer_ChatYou"), text);
        _chatInput.Text = string.Empty;
    }

    private void AddChatLine(string author, string text)
    {
        _chatLines.Add($"{DateTime.Now.ToString("t", CultureInfo.CurrentCulture)} {author}: {text}");
        while (_chatLines.Count > MaxChatLines)
        {
            _chatLines.RemoveAt(0);
        }
    }

    /// <summary>
    /// Whether the customer's computer is connected; if not, says so in the chat. Before the connection (or while
    /// reconnecting) chat, clipboard and files did nothing at all – a chosen file was dropped without a word.
    /// </summary>
    private bool IsConnected()
    {
        // Read once: the receive loop may change it meanwhile, and the note must match the answer.
        var ready = _session.IsReady;
        if (!ready)
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_NotConnected"));
        }

        return ready;
    }

    // ------------------------------------------------------------------ clipboard (manual, as in the browser viewer)

    private async Task SendClipboardAsync()
    {
        if (Clipboard is not { } clipboard || !IsConnected())
        {
            return;
        }

        string? text;
        try
        {
            text = await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_ClipboardBusy")); // another program holds the clipboard open
            return;
        }

        if (string.IsNullOrEmpty(text))
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_ClipboardEmpty")); // used to send nothing without a word
            return;
        }

        if (!IsConnected())
        {
            return; // the connection went while the clipboard was read
        }

        var payload = new SessionPayload { ClipboardText = new ClipboardText { Text = text } };
        if (text.Length > MaxClipboardLength || payload.CalculateSize() > FrameCodec.MaxPayloadSize)
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_ClipboardTooLarge"));
            return;
        }

        Send(payload);
    }

    private void OnRemoteClipboard(string text)
    {
        _remoteClipboard = text;
        if (!_clipboardCopy.IsVisible)
        {
            _clipboardCopy.IsVisible = true;
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_ClipboardReceived"));
        }
    }

    /// <summary>
    /// Types the clipboard text key by key on the remote computer: login screens, UAC and other secure prompts take no
    /// pasted text.
    /// </summary>
    private async Task TypeClipboardAsync()
    {
        if (Clipboard is not { } clipboard || !IsConnected())
        {
            return;
        }

        _stage.Focus(); // first, so no way out of here leaves the keyboard on this button (Enter would type again)
        string text;
        try
        {
            text = TypedText.Prepare(await Avalonia.Input.Platform.ClipboardExtensions.TryGetTextAsync(clipboard) ?? string.Empty);
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_ClipboardBusy"));
            return;
        }

        if (text.Length == 0)
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_ClipboardEmpty"));
            return;
        }

        if (text.Length > TypedText.MaxLength)
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Format("Viewer_TypeTooLong", TypedText.MaxLength));
            return;
        }

        if (!IsConnected())
        {
            return; // the connection went while the clipboard was read
        }

        Send(new SessionPayload { KeyEvent = new KeyEvent { Key = text, Down = true, TextMode = true } });
    }

    private async Task CopyRemoteClipboardAsync()
    {
        if (Clipboard is not { } clipboard || _remoteClipboard is not { } text)
        {
            return;
        }

        try
        {
            await clipboard.SetTextAsync(text);
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_ClipboardCopied")); // nothing on screen showed that it worked
        }
        catch (Exception ex) when (ex is ExternalException or InvalidOperationException)
        {
            // Windows: another program holds the clipboard open (OpenClipboard fails) – say so instead of nothing.
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_ClipboardBusy"));
        }
    }

    // ------------------------------------------------------------------ files

    public string DownloadDirectory => MKITS.SupportSuite.Common.Files.DownloadsFolder.Resolve();

    public Task<bool> ConfirmIncomingAsync(string fileName, long size, CancellationToken cancellationToken) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            NoteUnread(); // the customer offers a file and waits for the answer
            var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var dialog = new MessageWindow(
                Ui.Get("Viewer_FileConfirm_Title"), Ui.Format("Viewer_FileConfirm_Text", fileName, FormatSize(size), DownloadDirectory),
                Ui.Get("Viewer_FileAccept"), Ui.Get("Viewer_FileDecline"), answered: yes => answer.TrySetResult(yes));
            await using var registration = cancellationToken.Register(() => Dispatcher.UIThread.Post(dialog.Close));
            await dialog.ShowDialog(this);
            return await answer.Task;
        });

    public void OnProgress(string fileName, long done, long total) => Dispatcher.UIThread.Post(() =>
    {
        _fileProgress.Text = Ui.Format("Viewer_FileProgress", fileName, total == 0 ? 100 : done * 100 / total);
        _fileProgress.IsVisible = done < total;
    });

    public void OnFileReceived(string path) => Dispatcher.UIThread.Post(() =>
    {
        _fileProgress.IsVisible = false;
        AddChatLine(Ui.Get("App_Title"), Ui.Format("Viewer_FileReceived", path));
    });

    public void OnTransferFailed(string fileName, string reason) => Dispatcher.UIThread.Post(() =>
    {
        _fileProgress.IsVisible = false;
        AddChatLine(Ui.Get("App_Title"), Ui.ForTransferFailure(fileName, reason));
    });

    public void OnIncomingRefused(string fileName, long size, bool tooLarge) => Dispatcher.UIThread.Post(() =>
        AddChatLine(
            Ui.Get("App_Title"),
            Ui.Format(tooLarge ? "Viewer_FileTooLarge" : "Viewer_FileBusy", fileName, FormatSize(size), FormatSize(TransferFiles.MaxFileSize))));

    private async Task SendFileAsync()
    {
        if (!IsConnected())
        {
            return;
        }

        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions { AllowMultiple = false });
        if (picked.Count == 0 || picked[0].TryGetLocalPath() is not { } path || !IsConnected())
        {
            return; // nothing chosen, or the connection went while the file was chosen
        }

        await SendPathAsync(path);
    }

    /// <summary>
    /// The server ends a session at its maximum duration; the window says so 15, 5 and 1 minutes before (the time left
    /// comes with the launch link; older servers send none), instead of only when it is over.
    /// </summary>
    private void ScheduleEndWarnings(TimeSpan? endsIn)
    {
        if (endsIn is not { } left)
        {
            return;
        }

        foreach (var (after, minutes) in EndWarnings.For(left))
        {
            DispatcherTimer.RunOnce(
                () =>
                {
                    if (Volatile.Read(ref _disposed) == 0 && _end.IsEnabled)
                    {
                        AddChatLine(Ui.Get("App_Title"), Ui.Format("Viewer_EndsSoon", minutes));
                        NoteUnread();
                    }
                },
                after < TimeSpan.FromMilliseconds(1) ? TimeSpan.FromMilliseconds(1) : after);
        }
    }

    /// <summary>Files dragged onto the window are offered to the customer one after the other, as in the browser viewer.</summary>
    private async Task DropFilesAsync(DragEventArgs e)
    {
        if (e.DataTransfer.TryGetFiles() is not { } items)
        {
            return;
        }

        if (items.OfType<IStorageFolder>().Any())
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Get("Viewer_FolderNotSent")); // instead of dropping them without a word
        }

        var paths = items.OfType<IStorageFile>().Select(f => f.TryGetLocalPath()).OfType<string>().ToList();
        if (paths.Count == 0 || !IsConnected())
        {
            return;
        }

        if (paths.Count > MaxDroppedFiles)
        {
            // Said first: the files are offered one after the other, each waiting for the customer.
            AddChatLine(Ui.Get("App_Title"), Ui.Format("Viewer_FileTooMany", MaxDroppedFiles));
        }

        foreach (var path in paths.Take(MaxDroppedFiles))
        {
            if (Volatile.Read(ref _disposed) != 0 || !_session.IsReady)
            {
                break; // the connection went: the rest is not offered
            }

            await SendPathAsync(path);
        }
    }

    private async Task SendPathAsync(string path)
    {
        var name = Path.GetFileName(path);
        AddChatLine(Ui.Get("Viewer_ChatYou"), Ui.Format("Viewer_FileOffering", name));
        bool sent;
        try
        {
            sent = await _files.SendFileAsync(path, _closing.Token);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or OperationCanceledException or ObjectDisposedException)
        {
            sent = false;
        }

        if (Volatile.Read(ref _disposed) == 0)
        {
            AddChatLine(Ui.Get("App_Title"), Ui.Format(sent ? "Viewer_FileSent" : "Viewer_FileNotSent", name));
        }
    }

    private static string FormatSize(long bytes) => TransferFiles.FormatSize(bytes, CultureInfo.CurrentCulture);

    // ------------------------------------------------------------------ helpers

    private static string Truncate(string value, int length) => value.Length <= length ? value : value[..length];

    /// <summary>The wire name of a state (<c>WAITING_FOR_AGENT</c> …), the suffix of the status texts.</summary>
    private static string WireName(SessionStatus status) => status switch
    {
        SessionStatus.WaitingForAgent => "WAITING_FOR_AGENT",
        SessionStatus.WaitingForViewer => "WAITING_FOR_VIEWER",
        SessionStatus.AwaitingConsent => "AWAITING_CONSENT",
        SessionStatus.Active => "ACTIVE",
        SessionStatus.Suspended => "SUSPENDED",
        SessionStatus.Ended => "ENDED",
        _ => "WAITING_FOR_AGENT",
    };
}
