// SPDX-License-Identifier: AGPL-3.0-only
// Copyright (C) MK-ITSolutions and contributors

using System.Runtime.InteropServices;
using MKITS.SupportSuite.Agent.Core.Bridge;
using MKITS.SupportSuite.Agent.Core.Devices;
using MKITS.SupportSuite.Agent.Core.Features;
using MKITS.SupportSuite.Agent.Core.Logging;
using MKITS.SupportSuite.Agent.Linux.Platform;
using MKITS.SupportSuite.Common.Protocol.V0;
using MKITS.SupportSuite.Common.Transport;

namespace MKITS.SupportSuite.Agent.Linux.Permanent;

/// <summary>
/// The installed agent (<c>--agent-service</c>, systemd unit <c>mkits-agent.service</c>, root; ADR-0025). Holds the
/// permanent connection (<see cref="DeviceAgent"/>), the device identity and the end-to-end keys. Screen and input
/// go to the X display of whoever is logged on (<see cref="SessionDesktop"/>); chat, clipboard and files to the
/// session window in that user's session (<see cref="UserSessionBridge"/>). The shell runs here, as root – the
/// typical use on servers, which usually have no graphical session (permission "shell" in the device group).
/// </summary>
internal static class AgentService
{
    /// <summary>Exit code for problems a restart cannot fix (systemd: <c>RestartPreventExitStatus</c>).</summary>
    internal const int StopForGood = 78; // EX_CONFIG

    /// <summary>Forwarded to the user's session; the shell is not (it runs in the service).</summary>
    internal static readonly Channel[] UserChannels = [Channel.Chat, Channel.Clipboard, Channel.File];

    public static async Task<int> RunAsync()
    {
        if (!HostSystem.IsRoot)
        {
            Console.Error.WriteLine("--agent-service runs as the mkits-agent systemd service (root).");
            return 2;
        }

        using var stopping = new CancellationTokenSource();
        using var term = PosixSignalRegistration.Create(PosixSignal.SIGTERM, context =>
        {
            context.Cancel = true; // shut down cleanly instead of being killed
            stopping.Cancel();
        });
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, context =>
        {
            context.Cancel = true;
            stopping.Cancel();
        });

        AgentLog.Write($"service starting ({Common.ProductInfo.Version})");
        AgentConfig? config;
        try
        {
            config = AgentConfig.Load(AgentPaths.ConfigFile);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // There is a configuration, it just cannot be read now: systemd restarts the service (not exit 78).
            AgentLog.Write($"cannot read {AgentPaths.ConfigFile}: {ex.GetType().Name}: {ex.Message}");
            return 1;
        }

        if (config is null || ServerAddress.Parse(config.ServerUri) is not { } server)
        {
            AgentLog.Write($"no valid configuration in {AgentPaths.ConfigFile} – run: sudo mkits-agent --install --server https://<host> --token <token>");
            return StopForGood;
        }

        try
        {
            Directory.CreateDirectory(AgentPaths.DataDirectory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            var store = new EnrollmentAwareStore(
                new FileDeviceIdentityStore(AgentPaths.IdentityFile),
                onSaved: () => (config with { Token = null }).Save(AgentPaths.ConfigFile)); // the token is not needed any more

            // The journal adds timestamps itself.
            using var logs = new LineLoggerProvider(AgentLog.Write, LineLoggerProvider.ParseLevel(config.LogLevel), timestamps: false);
            var options = new DeviceAgentOptions
            {
                ServerUri = server,
                LoggerFactory = logs,
                EnrollmentToken = config.Token,
                Machine = new MachineInfo
                {
                    MachineName = Environment.MachineName,
                    OsName = "Linux",
                    OsVersion = RuntimeInformation.OSDescription,
                },
                Platform = "linux",
                UpdateHealthMarker = AgentPaths.UpdateConnectedMarker,
            };

            using var desktop = new SessionDesktop();
            // Wayland sessions: screen and input through the portal in the session window (ADR-0026).
            await using var bridge = new UserSessionBridge(
                new UserSessionConnector(), new HeadlessUserInterface(), UserChannels,
                desktopInUserSession: () => DesktopLocator.FindSession()?.Type == "wayland");
            await using var streamer = new ScreenStreamer(desktop);
            // The service's shells run as root anyway (ADR-0025), so "administrator" shells are the same (ADR-0028) –
            // and all of them need the "admin shell" permission (ADR-0029).
            var pty = new PtyShellHost(umask: "022"); // the usual root umask, not the service's 0077
            await using var shells = new ShellHandler(pty, elevatedHost: pty, hostIsAdmin: true);
            var serviceDesktop = new SwitchableHandler(() => !bridge.ForwardsDesktop, streamer, new QueuedInput(new InputHandler(desktop, desktop)));
            bridge.DesktopForwardingChanged += (_, _) => _ = serviceDesktop.RefreshAsync(stopping.Token); // log-on to Wayland, user switch
            using var awake = new KeepAwakeHandler(SleepInhibitor.HoldSystemAsync); // the session window asks the user's desktop
            await using var agent = new DeviceAgent(
                options, new ClientWebSocketConnector(), store, bridge, [serviceDesktop, bridge, shells, awake]);
            bridge.EndSessionRequested += (_, _) => _ = agent.EndSessionAsync();
            _ = AgentUpdater.RunAsync(server, agent, stopping.Token);
            using var network = NetworkWatch.Subscribe(agent.NetworkChanged); // back online: reconnect now, not after up to a minute

            var result = await agent.RunAsync(stopping.Token).ConfigureAwait(false);
            if (result != DeviceAgentStopReason.Cancelled)
            {
                AgentLog.Write($"agent stopped: {result} – run --install again with a valid enrollment token");
                return StopForGood;
            }

            AgentLog.Write("service stopped");
            return 0;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !stopping.IsCancellationRequested)
        {
            AgentLog.Write($"agent failed: {ex.GetType().Name}: {ex.Message}");
            return 1; // systemd restarts the service (Restart=on-failure)
        }
    }

    /// <summary>Removes the enrollment token from the configuration as soon as the identity is stored.</summary>
    private sealed class EnrollmentAwareStore(IDeviceIdentityStore inner, Action onSaved) : IDeviceIdentityStore
    {
        public DeviceIdentity? Load() => inner.Load();

        public void Save(DeviceIdentity identity)
        {
            inner.Save(identity);
            AgentLog.Write($"enrolled as device {identity.DeviceId}");
            onSaved();
        }

        public void Delete() => inner.Delete();
    }
}
