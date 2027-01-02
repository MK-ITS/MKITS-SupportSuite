// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Globalization;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Sessions;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Windows.UI;

/// <summary>
/// The always-visible session window (ADR-0014: a visible indicator and "End session" can never be hidden):
/// status, connected supporters, security code, chat and the end button. Implements the user-facing contracts
/// of the agent core; calls from background threads are marshalled to the UI thread.
/// </summary>
internal sealed class MainForm : Form, IAgentUserInterface, IChatPresenter, IClipboard, IFileTransferUi
{
    private readonly Label _status = new() { AutoSize = true, MaximumSize = new Size(380, 0), Font = new Font(SystemFonts.MessageBoxFont ?? DefaultFont, FontStyle.Bold) };
    private readonly Label _supporters = new() { AutoSize = true, MaximumSize = new Size(380, 0) };
    private readonly Label _recording = new() { AutoSize = true, MaximumSize = new Size(380, 0), Visible = false, ForeColor = Color.DarkRed };
    private readonly Label _securityCode = new() { AutoSize = true, MaximumSize = new Size(380, 0) };
    private readonly ListBox _chatLog = new() { Height = 140, Width = 380, HorizontalScrollbar = true };
    private readonly TextBox _chatInput = new() { Width = 300 };
    private readonly Button _send = new() { Text = UiText.Get("Chat_Send"), AutoSize = true };
    private readonly Button _elevate = new() { Text = UiText.Get("Elevate_Button"), AutoSize = true };
    private readonly Label _elevationState = new() { AutoSize = true, MaximumSize = new Size(380, 0) };
    private readonly Button _sendFile = new() { Text = UiText.Get("File_Send"), AutoSize = true, Enabled = false };
    private readonly Button _end = new() { Text = UiText.Get("EndSession"), AutoSize = true, BackColor = Color.Firebrick, ForeColor = Color.White };
    private readonly Button _newCode = new() { Text = UiText.Get("NewCode_Button"), AutoSize = true, Visible = false };
    private readonly Button _retry = new() { Text = UiText.Get("Retry_Button"), AutoSize = true, Visible = false };
    private readonly System.Windows.Forms.Timer _clipboardTimer = new() { Interval = 1000 };
    private readonly AgentSessionOptions _options;
    private readonly CancellationTokenSource _closing = new();

    /// <summary>Canceled when the window closes; unlike <see cref="_closing"/> usable after that, by work that is still winding down.</summary>
    private readonly CancellationToken _closed;

    private AgentSession? _session;
    private ChatHandler? _chat;
    private FileTransferHandler? _files;
    private ShellHandler? _shells;
    private ClipboardHandler? _clipboard;
    private readonly Platform.WindowsClipboard _systemClipboard = new();
    private ScreenSourceHolder? _screen;
    private Platform.SwitchableScreenSource? _screenSource;
    private Platform.SwitchableInputInjector? _inputInjector;
    private Elevation.HelperClient? _helper;
    private bool _ended;

    public MainForm(AgentSessionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _closed = _closing.Token;

        Text = UiText.Get("App_Title");
        FormBorderStyle = FormBorderStyle.FixedSingle;
        MaximizeBox = false;
        TopMost = true;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Padding = new Padding(12);
        StartPosition = FormStartPosition.Manual;

        var chatRow = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill };
        chatRow.Controls.Add(_chatInput);
        chatRow.Controls.Add(_send);

        var layout = new TableLayoutPanel { ColumnCount = 1, AutoSize = true, Dock = DockStyle.Fill };
        layout.Controls.Add(_status);
        layout.Controls.Add(_recording);
        layout.Controls.Add(_supporters);
        layout.Controls.Add(_securityCode);
        layout.Controls.Add(_chatLog);
        layout.Controls.Add(chatRow);
        layout.Controls.Add(_sendFile);
        layout.Controls.Add(_elevate);
        layout.Controls.Add(_elevationState);
        layout.Controls.Add(_newCode);
        layout.Controls.Add(_retry);
        layout.Controls.Add(_end);
        Controls.Add(layout);

        AcceptButton = _send;
        _send.Click += async (_, _) => await RunUntilClosedAsync(SendChatAsync);
        _end.Click += async (_, _) => await EndAsync();
        _sendFile.Click += async (_, _) => await RunUntilClosedAsync(SendFileAsync);
        _elevate.Click += async (_, _) => await RunUntilClosedAsync(ElevateAsync);
        _newCode.Click += (_, _) =>
        {
            NewCodeRequested = true;
            Close();
        };
        _retry.Click += (_, _) =>
        {
            RetryRequested = true;
            Close();
        };
        _clipboardTimer.Tick += async (_, _) => await RunUntilClosedAsync(PollClipboardAsync);
    }

    /// <summary>
    /// Only a new code helps (the code was refused, the session ended before the client got in, or it could not be
    /// resumed – <see cref="AgentSessionOptions.NeedsNewCode"/>) and the customer chose to enter a new one: the program
    /// then asks for it and starts again. Without it, the only way on was to download the program again with a new code.
    /// </summary>
    public bool NewCodeRequested { get; private set; }

    /// <summary>The server could not be reached and the customer wants to try again with the same code.</summary>
    public bool RetryRequested { get; private set; }

    // ------------------------------------------------------------------ IAgentUserInterface

    public Task<bool> RequestConsentAsync(ConsentPrompt prompt, CancellationToken cancellationToken) =>
        QuestionForm.AskAsync(OnUi, () => new ConsentForm(prompt), this, cancellationToken);

    /// <summary>Visible for as long as the session is recorded (ADR-0031).</summary>
    public void OnRecordingChanged(bool recording) => OnUi(() =>
    {
        _recording.Text = UiText.Get("Recording_Banner");
        _recording.Visible = recording;
    });

    public void OnStatusChanged(AgentStatus status, string? detail) => OnUi(() =>
    {
        _status.Text = status switch
        {
            AgentStatus.Connecting => UiText.Format("Status_Connecting", detail),
            AgentStatus.WaitingForSupporter => UiText.Format("Status_WaitingForSupporter", detail),
            AgentStatus.AwaitingConsent => UiText.Get("Status_AwaitingConsent"),
            AgentStatus.Active => UiText.Get("Status_Active"),
            AgentStatus.Reconnecting => UiText.Get("Status_Reconnecting"),
            // Protocol error codes are upper case (CODE_INVALID); end reasons are lower case (ended_by_supporter).
            _ => detail is not null && string.Equals(detail, detail.ToUpperInvariant(), StringComparison.Ordinal)
                ? UiText.ForError(detail)
                : UiText.Get("Status_Ended"),
        };

        if (status == AgentStatus.Ended)
        {
            var next = AgentSessionOptions.NextStep(detail, _session?.WasConnected == true);
            _newCode.Visible = next == CustomerNextStep.NewCode;
            _retry.Visible = next == CustomerNextStep.Retry;
            _helper?.Shutdown();
            _elevate.Enabled = false;
            _ended = true;
            _end.Enabled = false;
            _send.Enabled = false;
            _clipboardTimer.Stop();
        }
        else if (status == AgentStatus.Active)
        {
            _clipboardTimer.Start();
        }

        _sendFile.Enabled = status == AgentStatus.Active;
    });

    public void OnSupportersChanged(IReadOnlyList<string> displayNames) => OnUi(() =>
        _supporters.Text = displayNames.Count == 0 ? string.Empty : UiText.Format("Supporters", string.Join(", ", displayNames)));

    public void OnSecurityCode(string supporterDisplayName, string securityCode) => OnUi(() =>
        _securityCode.Text = UiText.Format("SecurityCode", supporterDisplayName, securityCode) + Environment.NewLine + UiText.Get("SecurityCodeHint"));

    // ------------------------------------------------------------------ IChatPresenter

    public void ShowMessage(string author, string text, DateTimeOffset timestamp) => OnUi(() =>
    {
        _chatLog.Items.Add($"{timestamp.ToLocalTime().ToString("t", CultureInfo.CurrentCulture)} {author}: {text}");
        while (_chatLog.Items.Count > ChatHandler.MaxShownLines)
        {
            _chatLog.Items.RemoveAt(0);
        }

        _chatLog.TopIndex = _chatLog.Items.Count - 1;
        if (WindowState == FormWindowState.Minimized)
        {
            WindowState = FormWindowState.Normal;
        }
    });

    // ------------------------------------------------------------------ IClipboard (STA: UI thread only)

    public bool TryGetText(out string? text)
    {
        var (readable, current) = InvokeOnUi(() => (_systemClipboard.TryGetText(out var t), t));
        text = current;
        return readable;
    }

    /// <summary>Posted: the receive loop must never wait for the UI thread.</summary>
    public Task<bool> SetTextAsync(string text)
    {
        var written = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!OnUi(() => written.TrySetResult(Platform.WindowsClipboard.TrySetText(text))))
        {
            written.TrySetResult(false); // the window is gone
        }

        return written.Task;
    }

    // ------------------------------------------------------------------ IFileTransferUi

    public string DownloadDirectory => MKITS.SupportSuite.Common.Files.DownloadsFolder.Resolve();

    public Task<bool> ConfirmIncomingAsync(string? supporter, string fileName, long size, CancellationToken cancellationToken) => QuestionForm.AskAsync(
        OnUi,
        () => new QuestionForm(
            UiText.Get("File_Confirm_Title"), UiText.Format("File_Confirm_Text", fileName, FormatSize(size), DownloadDirectory, supporter ?? UiText.Get("File_Confirm_Supporter")),
            UiText.Get("File_Accept"), UiText.Get("File_Decline")),
        this,
        cancellationToken);

    public void OnFileReceived(string path) => ShowMessage(UiText.Get("App_Title"), UiText.Format("File_Received", path), DateTimeOffset.Now);

    public void OnTransferFailed(string fileName, string reason) =>
        ShowMessage(UiText.Get("App_Title"), UiText.ForTransferFailure(fileName, reason), DateTimeOffset.Now);

    // ------------------------------------------------------------------ lifecycle

    protected override async void OnShown(EventArgs e)
    {
        base.OnShown(e);

        var area = Screen.PrimaryScreen?.WorkingArea ?? new Rectangle(0, 0, 1024, 768);
        Location = new Point(area.Right - Width - 16, area.Bottom - Height - 16);

        _screen = new ScreenSourceHolder();
        _chat = new ChatHandler(this);
        _files = new FileTransferHandler(this);
        // Administrator shells only while administrator mode (the SYSTEM helper) is on (ADR-0028).
        _shells = new ShellHandler(new Platform.ConPtyShellHost(), new Elevation.HelperShellHost(() => _helper));
        _clipboard = new ClipboardHandler(this);
        _screenSource = new Platform.SwitchableScreenSource(_screen.Source);
        _inputInjector = new Platform.SwitchableInputInjector(new Platform.SendInputInjector());
        var streamer = new ScreenStreamer(_screenSource);
        var input = new QueuedInput(new InputHandler(_inputInjector, _screenSource));

        using var awake = new KeepAwakeHandler(Platform.PowerRequest.HoldAsync);

        _session = new AgentSession(_options, new ClientWebSocketConnector(), this, [streamer, input, _clipboard, _chat, _files, _shells, awake]);
        try
        {
            var result = await _session.RunAsync(_closed);
            if (!result.Succeeded)
            {
                OnStatusChanged(AgentStatus.Ended, result.ErrorCode);
            }
        }
        catch (OperationCanceledException)
        {
            // window closed
        }
        finally
        {
            await streamer.DisposeAsync();
            await _shells.DisposeAsync();
            await _session.DisposeAsync();
        }
    }

    protected override async void OnFormClosing(FormClosingEventArgs e)
    {
        ArgumentNullException.ThrowIfNull(e);

        if (!_ended && _session is { } running && e.CloseReason is not CloseReason.UserClosing)
        {
            // Windows shuts down or the user logs off (often the supporter's own restart): canceling the close would hold
            // that up ("this app is preventing shutdown"). Tell the server, but wait only a moment.
            _ended = true;
            try
            {
                Task.Run(running.EndAsync).Wait(TimeSpan.FromSeconds(2));
            }
            catch (AggregateException)
            {
                // the connection is gone; the server notices
            }
        }
        else if (!_ended && _session is not null)
        {
            // Closing the window ends the session cleanly (the supporter sees "ended by customer").
            e.Cancel = true;
            await EndAsync();
            Close();
            return;
        }

        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _closing.Cancel();
            _clipboardTimer.Dispose();
            _helper?.Dispose();
            _screen?.Dispose();
            _closing.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task EndAsync()
    {
        _ended = true;
        _end.Enabled = false;
        if (_session is { } session)
        {
            await session.EndAsync();
        }
    }

    /// <summary>Work started by a button or a timer: closing the window cancels it, which is no error to report.</summary>
    private async Task RunUntilClosedAsync(Func<Task> work)
    {
        try
        {
            await work();
        }
        catch (OperationCanceledException) when (_closed.IsCancellationRequested)
        {
            // window closed
        }
    }

    private async Task SendChatAsync()
    {
        var text = _chatInput.Text.Trim();
        if (text.Length == 0 || _session is null || _chat is null)
        {
            return;
        }

        _chatInput.Clear();
        ShowMessage(UiText.Get("Chat_You"), text, DateTimeOffset.Now);
        if (!await _chat.SendAsync(_session, Environment.UserName, text, _closed))
        {
            ShowMessage(UiText.Get("App_Title"), UiText.Get("Chat_Pending"), DateTimeOffset.Now);
        }
    }

    /// <summary>
    /// "Restart with administrator rights" (ADR-0021): UAC prompt on this computer, then capture and input run through
    /// the privileged helper (secure desktop, UAC prompts, lock screen, Ctrl+Alt+Del). The session continues.
    /// </summary>
    private async Task ElevateAsync()
    {
        _elevate.Enabled = false;
        _elevationState.Text = UiText.Get("Elevate_Waiting");
        var helper = await Elevation.HelperClient.ElevateAsync(_closed);
        if (_ended || IsDisposed)
        {
            // The session ended while the Windows prompt was open: the helper with SYSTEM rights must not stay.
            helper?.Shutdown();
            helper?.Dispose();
            _elevationState.Text = string.Empty;
            return;
        }

        if (helper is null || _screenSource is null || _inputInjector is null)
        {
            _elevationState.Text = UiText.Get("Elevate_Failed");
            _elevate.Enabled = !_ended;
            return;
        }

        _helper?.Dispose(); // a previous, disconnected helper
        _helper = helper;
        helper.Disconnected += (_, _) => OnUi(() =>
        {
            _screenSource.Current = _screen!.Source;
            _inputInjector.Current = new Platform.SendInputInjector();
            _elevationState.Text = UiText.Get("Elevate_Lost");
            _elevate.Enabled = !_ended;
        });
        _screenSource.Current = helper;
        _inputInjector.Current = helper;
        _elevationState.Text = UiText.Get("Elevate_Active");
        if (_session is not null && _chat is not null)
        {
            await _chat.SendAsync(_session, UiText.Get("App_Title"), UiText.Get("Elevate_ChatNotice"), _closed);
        }
    }

    private async Task SendFileAsync()
    {
        if (_session is null || _files is null)
        {
            return;
        }

        if (!FileTransferHandler.HasReceiver(_session))
        {
            // Nobody to offer it to: say so before the file is chosen ("not sent" alone did not say why).
            ShowMessage(UiText.Get("App_Title"), UiText.Get("File_NoSupporter"), DateTimeOffset.Now);
            return;
        }

        using var dialog = new OpenFileDialog { CheckFileExists = true, Multiselect = false };
        if (dialog.ShowDialog(this) != DialogResult.OK)
        {
            return;
        }

        var name = Path.GetFileName(dialog.FileName);
        ShowMessage(UiText.Get("Chat_You"), UiText.Format("File_Offered", name), DateTimeOffset.Now);
        if (!FileTransferHandler.HasReceiver(_session))
        {
            // The supporter left while the dialog was open.
            ShowMessage(UiText.Get("App_Title"), UiText.Get("File_NoSupporter"), DateTimeOffset.Now);
            return;
        }

        var sent = await _files.SendFileAsync(_session, null, dialog.FileName, _closed);
        ShowMessage(UiText.Get("App_Title"), UiText.Format(sent ? "File_Sent" : "File_NotSent", name), DateTimeOffset.Now);
    }

    private static string FormatSize(long bytes) => Common.Files.TransferFiles.FormatSize(bytes, CultureInfo.CurrentCulture);

    private async Task PollClipboardAsync()
    {
        if (_session is not null && _clipboard is not null)
        {
            await _clipboard.PollAsync(_session, _closed);
        }
    }

    /// <summary>Returns <c>false</c> if the window is gone and the action does not run.</summary>
    private bool OnUi(Action action)
    {
        if (IsDisposed)
        {
            return false;
        }

        if (!InvokeRequired)
        {
            action();
            return true;
        }

        try
        {
            BeginInvoke(action);
            return true;
        }
        catch (InvalidOperationException)
        {
            return false; // closed at this very moment
        }
    }

    private T? InvokeOnUi<T>(Func<T> func)
    {
        if (IsDisposed)
        {
            return default;
        }

        try
        {
            return InvokeRequired ? (T?)Invoke(func) : func();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return default; // clipboard is locked by another application – try again next time
        }
        catch (InvalidOperationException)
        {
            return default; // closed at this very moment
        }
    }

    /// <summary>Owns the screen source so it is disposed with the window.</summary>
    private sealed class ScreenSourceHolder : IDisposable
    {
        public Platform.DesktopScreenSource Source { get; } = new();

        public void Dispose() => Source.Dispose();
    }
}
