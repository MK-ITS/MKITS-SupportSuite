# Release candidate test

Checklist for trying out a release candidate (`vX.Y.Z-rc.N`) on real computers before it becomes a release
(WORKPLAN 15.4). CI already tests the code end to end, but on Linux runners with virtual displays; this list covers
what only real machines show: drivers, UAC and login screens, real Wayland desktops, real networks.

Note each result in the matrix at the end. A failed item becomes a GitHub issue with the steps, the version and the
log of the installed agent if one was involved (Windows: `%ProgramData%\MKITS-SupportSuite\agent\agent.log`, Linux:
`journalctl -u mkits-agent`) – never with session codes or passwords.

## 0. Preparation

- A test server set up with the [installation guide](installation.md), with the release candidate's image tag
  (`X.Y.Z-rc.N`), a real domain and a TLS certificate. Check the downloaded release files against `SHA256SUMS`
  ([releasing.md](../../releasing.md)).
- Two accounts: an Admin and a User who acts as supporter.
- Test computers from the matrix below. A second network for the customer side (e.g. a phone hotspot) shows problems
  with real routers and proxies.

## 1. Server and web UI

- [ ] First-run setup with the setup token from the container log; the Admin has to set up two-factor authentication.
- [ ] Five wrong passwords from one address → the address is banned (*IP bans*); the e-mail arrives if SMTP is set up;
  lifting the ban works.
- [ ] Switching the language (German/English) under *My account*.
- [ ] *Users*: edit a user, and reset their password while they are in a session: their viewer (browser and desktop) closes with
  *Your login has ended*, the customer sees them leave, and after logging in they can open the session again. Delete a
  user: the audit log still shows the name.
- [ ] A wrong authenticator code: the message shows the server's time, and it is right.
- [ ] `mkits-backup.sh`, then change something (a user, a device), then `mkits-restore.sh` with that archive: the change is
  undone, devices reconnect, logging in and playing back a recording work. A device enrolled after the backup appears under
  *Devices* → *Unknown computers*, and `--install … --reenroll` brings it back.
- [ ] *Audit log*: *Verify integrity* reports no problem; *Export CSV* opens in a spreadsheet.

## 2. Ad-hoc session – Windows 10/11

- [ ] The supporter creates a session; on the Windows computer the portal accepts the code and downloads
  `MKITS-Support_*.exe`. SmartScreen warns, because the client is not signed yet (*More info → Run anyway*).
- [ ] The consent dialog names the supporter and the permissions; *Deny* stops the connection, *Allow* connects.
- [ ] The security code is the same in the viewer and in the client window.
- [ ] Screen: a picture within a few seconds, smooth movement, *Best quality* is sharp; switching monitors; *1:1*.
- [ ] Mouse, wheel and keyboard, including umlauts and AltGr characters on a German layout; *Win*, *Alt+Tab*.
- [ ] Chat both ways; a file in both directions (the other side has to accept); clipboard both ways.
- [ ] *Terminal* (PowerShell) with the rights of the logged-on user.
- [ ] *Restart with administrator rights*: Windows asks (UAC); afterwards UAC prompts and Ctrl+Alt+Del can be seen and
  used, the lock screen (Win+L) can be seen and unlocked, and the *Admin terminal* runs as SYSTEM (`whoami`).
- [ ] Without administrator rights, open a UAC prompt or lock the computer (Win+L): after a few seconds the viewer says
  that there is no picture; afterwards the picture comes back by itself, on the same monitor.
- [ ] Without administrator rights, start Task Manager as administrator on the customer's computer and click into it: the
  viewer says that Windows ignores the clicks; a click into another window takes the notice away.
- [ ] Hold *Ctrl* in the viewer, open a UAC prompt on the customer's computer, let go of *Ctrl* and answer the prompt: a
  letter typed there afterwards is a letter, not a shortcut.
- [ ] *Type clipboard* into a text editor, with a text that has umlauts and a password with special characters: Windows,
  Linux with X11 and Linux with Wayland.
- [ ] Set the customer's computer to sleep after one minute and only watch for five minutes: it stays on; two minutes after
  the supporter has left it goes to sleep as usual. The same on an installed device and on Linux.
- [ ] Start the client in a Remote Desktop session and choose *Restart with administrator rights*: the supporter still sees
  the Remote Desktop session, not the login screen at the console.
- [ ] Change the resolution, and unplug and plug in a second monitor, with and without administrator rights: the picture
  and the monitor list follow within a few seconds.
- [ ] After an elevated session `sc query type= service state= all | findstr MKITSSupport-` shows nothing; then start
  another elevated session, restart the computer from the *Admin terminal* (`shutdown /r /t 0`) and check again after
  the reboot – the temporary service has removed itself.
- [ ] Join the session as a second supporter (an Admin), once with each viewer: both see each other's name and who has mouse
  and keyboard; *Take over mouse and keyboard* works in both directions, also while the other one holds a key.
  Write to the customer from each: the other one sees it too, marked *(supporter)*. Let the customer send a file: the one
  who accepts gets it at once, also while the other one has not answered. *End session* asks *End for everybody?*.
- [ ] Managed device with nobody logged on: a chat message and a file are answered with the reason at once.
- [ ] Turn off the customer's network for about 20 seconds: the session continues without asking again.
- [ ] Ending works from both sides; the session list shows the session as ended.
- [ ] Start the client with a code that has expired (or was used already): it offers *Enter a new code*; a new code
  from *Sessions* entered there starts the session without a new download (Windows and Linux).
- [ ] Start the client without a network: it offers *Try again*, and with the network it connects with the same code.
- [ ] Turn off the customer's network and click *End session* meanwhile: the window shows that the session has ended.
- [ ] Send a file to the customer and close the viewer before they answer: the question disappears.
- [ ] Restart Windows during a session: the client does not hold up the shutdown.
- [ ] Desktop viewer: download it on *Sessions*, start it once, then *Desktop viewer* opens the session; the first time
  it asks whether to trust the server.
- [ ] Connection losses on the supporter's side: turn off the supporter's network for about two minutes – both
  viewers show *Connection lost – reconnecting …* within 40 seconds and connect again by themselves; the customer is not
  asked again, mouse and keyboard work, open terminals are marked as ended. After more than three minutes the desktop
  viewer offers *Open again*, which opens a new window via the browser.
- [ ] Switch the supporter's computer, then the customer's, from Wi-Fi to a mobile hotspot during a session: it goes on
  within a minute.
- [ ] Restart the customer's router during a session: the session goes on.
- [ ] Turn off the supporter's network, click *End session* in the browser viewer and turn it on again: the session ends.
- [ ] A large file (several hundred MB) over a slow supporter link (e.g. a mobile hotspot) both ways: it arrives
  completely, the session stays connected; cancelling or disconnecting midway reports the file as failed on both sides.
- [ ] In the *Terminal*, a command with a lot of output (e.g. `Get-ChildItem C:\ -Recurse`) does not disconnect the
  viewer.
- [ ] Switch away from the viewer with Alt+Tab (browser and desktop viewer), come back and click into an editor on the
  remote computer: the click is a normal click (Alt is not stuck).
- [ ] Browser viewer, connected: Ctrl+W or F5 makes the browser ask before it leaves; *Stay on page* keeps the session.
  In a narrow window (half a laptop screen) the chat is below the screen. On a touchscreen a window on the remote
  computer can be dragged. *Send clipboard* with an empty clipboard says so in the chat.

## 3. Ad-hoc session – Linux

For each Linux desktop in the matrix (GNOME on Wayland and on X11, KDE, arm64 if available):

- [ ] The AppImage from the portal starts after it was made executable (see the [customer guide](customer.md)).
- [ ] Wayland: the desktop asks which screen to share and whether to allow remote control; then picture and input
  work. X11: picture and input work without a question.
- [ ] With the GStreamer H.264 plug-ins installed the picture is smooth video; without them it still works (single
  images).
- [ ] Chat, files, clipboard and terminal as in section 2.

## 4. Installed agent – Windows (incl. Windows Server)

- [ ] The Admin creates a device group and an enrollment token; the install command on the device (as administrator)
  enrolls it; with *New devices need approval* it waits until approved.
- [ ] The consent policies *Ask every time*, *Notify only* and *Silent* behave as described in the
  [administration guide](administration.md).
- [ ] After a restart the device is online again without anyone logging on; the logon screen can be seen and used, and
  logging on remotely works.
- [ ] While a user is logged on, the session window offers chat, files, clipboard and a shell with that user's rights.
- [ ] The *Admin terminal* only works with the *Admin shell* permission.
- [ ] In a terminal, print a lot of text (`dir C:\ /s`) and close the terminal meanwhile: picture and chat go on.
- [ ] Unplug the network, click *End session* at once and plug it in again after 20 seconds: the supporter does not come back.
- [ ] Uninstalling removes the service.
- [ ] Once the release key is set up: the agent updates itself to a newer build.

## 5. Installed agent – Linux

- [ ] Installing the `.deb` and enrolling it as described in the administration guide; the service runs.
- [ ] Logged-on X11 and Wayland desktops: picture and input (on Wayland the desktop asks the first time).
- [ ] Wayland: while the desktop asks for the screen, write a chat message: the user sees it at once. Stop the sharing in the
  desktop's own indicator: the picture disappears and the viewer says that there is no screen.
- [ ] Nobody logged on: an X11 login screen (LightDM, SDDM, GDM without Wayland) can be seen and used. GDM's Wayland
  login screen cannot be reached – that is known and documented.
- [ ] Log out of the X11 desktop during a session, several times: the picture changes to the login screen, and the service keeps
  running (`systemctl status` shows no restart).
- [ ] Root terminal with the *Admin shell* permission.
- [ ] Removing the package removes the service.

## 6. Session recording

- [ ] A device group with recording *Always*: the device shows that the session is recorded; *Admin → Recordings*
  plays it back; opening and deleting it appear in the audit log.
- [ ] Recording *Optional*: the supporter can choose *Connect and record*; ad-hoc sessions offer the checkbox.

## 7. Result matrix

| Platform | Ad-hoc | Installed agent | Notes |
|---|---|---|---|
| Windows 10 22H2 | | | |
| Windows 11 (current version) | | | |
| Windows Server 2016 / 2019 / 2022 / 2025 | | | |
| Debian 12 / 13 (GNOME, KDE) | | | |
| Ubuntu LTS (GNOME on Wayland and on X11) | | | |
| Linux arm64 (e.g. Raspberry Pi OS 64-bit) | | | |
| Viewer in Chrome/Edge, Firefox, Safari | | – | |
| Desktop viewer on Windows / Linux | | – | |

Android is not part of the first release; it gets its own checklist with its download (WORKPLAN 12.5).
