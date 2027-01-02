# Changelog

All notable changes to MKITS-SupportSuite are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), versions follow [Semantic Versioning](https://semver.org/).
How a release is made: [docs/releasing.md](docs/releasing.md).

## [Unreleased]

## [0.1.0] - unreleased

First release: self-hosted server with browser and desktop viewer, Windows and Linux clients.

### Server

- Docker image (`ghcr.io/mk-its/mkits-supportsuite-server`) with SQLite, first-run setup with a one-time token,
  nginx example with TLS, rate limits and WebSocket settings.
- Users and roles (Admin, Supporter), ASP.NET Core Identity, TOTP two-factor authentication (mandatory for Admins,
  optionally for Users with `Mkits__Security__RequireTwoFactorForUsers`; every code works only once; changes of
  users, devices, permissions, tokens and IP lists ask for a fresh code, valid 10 minutes; new recovery codes need a
  current code, and a wrong current password when changing it counts as a failed login),
  recovery codes, IP bans after failed attempts, in-app rate limits; the last active Admin cannot be disabled or
  demoted, also not by two Admins at the same moment; disabling a user or reducing their permissions removes them from
  the sessions they are connected to right away.
- Users can be edited (user name, e-mail, display name) and deleted; sessions, recordings and audit entries of a deleted
  user stay until their retention ends. Codes that a disabled or deleted user gave out and nobody used become invalid.
- Viewers end with the login they were opened with: after logging out, a changed or reset password, or a changed second
  factor. Before, they stayed connected until the session ended (security review F37). A supporter who is renamed during
  a session can still come back after a lost connection.
- Ad-hoc sessions with single-use 8-digit codes (10 minutes), customer portal with client download, several supporters
  per session.
- Installed devices: enrollment tokens, device groups with permissions and consent policies, online status, update
  distribution; the admin device list can be searched and filtered, and Admins get an e-mail when devices await
  approval (at most one per 10 minutes); names reported by agents are stored without control or format characters.
- Relay with end-to-end encryption (ECDH P-256, HKDF, AES-256-GCM), security code for comparison, per-channel
  permission checks.
- Daily check for a newer server release with an e-mail to the Admins (once per release; `Mkits__Updates__CheckForServerUpdates`,
  on by default).
- `recover-admin <user name>` on the server recovers an Admin who lost the password or the second factor: it sets a new
  password, removes two-factor authentication, unlocks the account, audits `user.recovered` and e-mails all Admins
  (ADR-0038).
- `deploy/docker/mkits-backup.sh`: consistent daily backup of the data volume with rotation (`KEEP`), a free-space
  check and a check that the volume really holds the database; the server is always started again. The settings (`.env`,
  `docker-compose.yml`) are saved next to it; they are not in the volume. Only root can read the archives (security review
  F36).
- `deploy/docker/mkits-restore.sh` puts a backup back: it reads the whole archive before it changes anything, saves the
  current data first, and leaves the server stopped if it fails half-way. Before, six commands had to be typed by hand,
  the first of which deleted all data. The guide says what to check afterwards (access revoked since the backup is
  valid again).
- *Devices* lists unknown computers: agents that are refused because their device is not on this server – enrolled after
  the backup that was restored, or removed while the agent stayed installed. Nothing showed them before.
- A server refuses a database that a newer version has used, and its log says what to do. Before, it started and failed
  later in some other way.
- The database is read through once a day; if it is damaged, the Admins get an e-mail before the rotation has replaced the
  last good backup.
- Recording files that are not in the database (left by a crash, or the database was restored without them) are deleted
  after the retention period. Nobody could see or delete them.
- The TLS certificate of the public address is checked daily; the Admins get an e-mail 14 days before it expires
  (`Mkits__CertificateCheck__WarnDays`) – Let's Encrypt no longer sends reminders.
- Free space on the data volume is watched: below `Mkits__Storage__MinFreeMegabytes` (default 2048) recordings stop,
  the Admins get an e-mail (at most once a day) and `/health` reports `Degraded`, so a full volume cannot break logins
  and the audit log.
- Tamper-evident audit log with CSV export, checked daily by the server (e-mail to the Admins if damaged; old entries
  are then kept for 30 days as evidence), health endpoints, Prometheus metrics (`/metrics`).
- Agent updates are checked: if a new version does not connect to the server within three minutes, the previous one is
  restored (Windows and – new – Linux) and that version is skipped for a day (ADR-0036).
- The picture no longer freezes for the rest of a session when the browser viewer cannot decode a frame: every frame
  is acknowledged, and the agent continues after 15 s without acknowledgements.
- A permanent device that connects again closes its older connection with `SUPERSEDED`; that agent waits five minutes
  instead of reconnecting at once, so a cloned machine no longer pushes its twin out every second (admin guide 5.3).
- History retention: audit entries, ended sessions and expired IP bans are deleted after 90 days
  (`Mkits__History__RetentionDays`, `0` = keep forever); the deletion is recorded in the audit log, whose integrity
  check still passes (ADR-0035).
- Branding: organization name, logo, accent color and a text for customers on the portal (`Mkits__Branding__*`,
  ADR-0034).
- Session recording: per device group (*Off*, *Optional*, *Required*) and for ad-hoc sessions, recorded by the agent
  and encrypted to the server's recording key, player for Admins, retention (ADR-0031); the customer is told in the
  consent dialog and sees a banner for as long as the session is recorded, also on installed agents; installed Linux
  agents record screen stills on X11 and on Wayland (from the user's session).
- One failed screen capture (e.g. a display mode change) no longer ends the images of a recording for the rest of the
  session.
- Authenticator keys and recovery codes are encrypted in the database (existing ones at the next start), so a copy of the
  database alone no longer contains working second factors; the login takes the same time for unknown user names.
- Windows agent update: an update that fails early (disk full, the service does not stop in time) can no longer replace the
  installed program with an incomplete or older copy, and the service is started again in every case. Updating and reinstalling wait until the ending service has released
  its program file.
- Linux agent update: waits up to five minutes for the package manager, leaves the running service alone when nothing was
  installed, and goes back to the previous version without needing free space.
- Enrollment survives a connection that breaks at the wrong moment: a token for one device is not used up without a
  device any more.
- One failing function (clipboard, input, …) no longer ends the session, or restarts the installed agent.
- A session ends reliably: also when the customer's client disconnects right after *End session*, or when the database
  cannot be written at that moment (before, the supporter could stay connected). A code used by a client that did not get
  into the session no longer leaves a session that waits for hours.
- The backup script starts the server again when it is interrupted (Ctrl+C, closed terminal, shutdown) and deletes
  leftovers of an interrupted backup.
- Devices can be renamed (*Device administration*); until now they kept the computer's name.
- An open *Sessions* or *My devices* page stops showing data when its user is disabled, loses the Admin role or gets a
  new password, and when they log out in another tab; logging out also invalidates copies of the login cookie.
- An Admin can no longer ban or deny the address they are working from by mistake; lifting a ban lifts every active ban
  of that network; the reasons of automatic bans are shown in plain words (page and e-mail); incomplete addresses such
  as `192.168.1` are refused instead of being read as another address, `192.0.2.7/24` is accepted as the network.
- Lists of devices, groups and users are sorted as expected (ignoring case, `PC-2` before `PC-10`); device lists show
  the first 200 entries; results of actions stay visible while scrolling; deleting a group asks first.
- Audit log: the search finds entries by user, device and group name, targets show the names of devices and groups, and
  recording events (who viewed or deleted one) can be filtered.
- Recovery codes are accepted as typed from paper: lower case, without the hyphen, with spaces.
- Error pages in the browser: unknown address, outdated page, too many attempts and unexpected errors are explained in
  the user's language, instead of raw JSON or an empty page.
- *Browser language* in the profile takes effect again after another language had been chosen; logging out in a second
  tab no longer ends in an error.
- Admin pages that stay open work with the current accounts: changes to a user who signed in meanwhile no longer fail
  (a two-factor reset even reported success), and two Admins disabling each other from open pages can no longer leave
  the server without an Admin.
- The list of recordings names the customer and the supporter and shows the size of a running recording. A recording left
  open by a crash of the server is closed at the next start (marked *incomplete*) instead of being listed as running;
  deleting an earlier recording no longer stops the running one of the same session; a key file cut off by a full disk
  no longer stops all further recordings; opening a recording is audited once instead of twice.
- Code-level security review against OWASP ASVS, plus a follow-up review of the later features
  (`docs/security-review.md`): GitHub Actions pinned to commit SHAs, recording size limits that survive agent
  restarts, at most 20 outstanding viewer tickets per user; ad-hoc agents enforce the customer's consent themselves
  (not on the server's word alone), and supporters' input pauses while the customer answers a question.
- IP bans count only what can be a sign of guessing: a genuine enrollment token that expired, was revoked or used up,
  and a genuine viewer ticket that expired or was used already, are refused without counting – so a deployment that
  outlived its token, or a launch link opened twice, cannot ban a customer's or the support team's office.
- Admin e-mails: only IP ban e-mails count toward `Mkits__Smtp__MaxNotificationsPerHour`, and they are queued apart
  from the rare notifications (tampered audit log, certificate, disk space, release), which a flood of bans can no longer
  suppress.
- Customer portal: the code hint shows the configured length and validity (`Mkits__Sessions__CodeLength`,
  `CodeLifetime`), and Linux customers are told how to make the downloaded AppImage executable.
- Docker Compose loads `.env` into the server (`env_file`), so settings placed there (SMTP, IP ban lists, …) take
  effect; the installation guide asks for the office's address on the allow list.
- nginx example sized for a support team behind one address: only sign-in submissions count for the strict limit
  (20/min), browser WebSockets have a zone of their own, and limits answer 429.
- A blocked address no longer gets an empty page: a browser shows *Access blocked* with the address (in English or
  German, without reason or duration), so a customer can tell the administrator. The *IP bans* page shows the newest
  200 bans and finds the one that covers an address (also an IPv6 /64), so it stays usable after an attack.
- The portal recommends the arm64 client on ARM computers (Raspberry Pi) also in Chrome-based browsers, whose
  User-Agent reports x86-64 on every Linux computer; it asks them for the real architecture (client hint).
- A setup that created the first account but could not make it an Admin removes the account again, so the same user
  name works on the next try.
- A session code that was already used (the customer started the client twice, or typed the code on the portal again)
  is answered with *already used* (`CODE_USED`) instead of *invalid*, and no longer counts toward an IP ban – five such
  mistakes used to block the customer's whole network for seven days.
- A restart or update ends the running sessions as *server restarted* – agents and viewers see it at once instead of
  trying to reconnect, recordings are finalized, and the server stops within seconds instead of being killed.
- The portal tells a customer on a device without a support program (a Mac, an iPhone, an Android phone) to use a
  Windows or Linux computer, instead of offering downloads that would not start there.
- When an interactive page fails unexpectedly, it says so (with *Reload*) instead of simply no longer reacting.
- *Send test e-mail* reports every failure (also a rejected certificate of the mail server) and gives up after 30
  seconds with a hint, instead of ending the page with an error or waiting for minutes.
- *Sessions*, *My devices* and the administrators' device list follow changes by themselves (every 5 and 10 seconds):
  the supporter who gave out a code sees the customer connect, an administrator sees a new device waiting for
  approval, without pressing *Refresh*. While a customer waits for the supporter's viewer, the *Sessions* tab title
  shows it, e.g. *(1) Sessions*.
- Web UI and all texts in English and German (a test checks that every text of the server, the agents and the desktop
  viewer exists in both, with the same placeholders).
- Many devices at once no longer hold up running sessions. When all of 1000 installed devices came back together (a
  restart of the server), or hundreds were enrolled at the same time, connections that were already there waited up to
  three seconds for the database. *Last seen*, address and version are now stored together, and enrollments queue.
- A changed consent policy of a device group applies to the next session, also on devices that are online; before, they
  kept the old one until they connected again (security review F34).
- A correction of a computer's clock (time synchronization after the start, a virtual machine that was paused) no longer
  disturbs anything. Set forward by two minutes on the server, it cut all connections; set back by an hour on the
  customer's computer, it froze the picture for an hour; during an agent update, it undid the update.
- A server that starts with a date in the future no longer deletes all recordings and the whole history at once: after a
  jump of the date nothing is deleted for a day, and the Admins get an e-mail (security review F35).
- The Admins get an e-mail when the server's clock is wrong by more than a minute, and the message about a refused
  authenticator code shows the server's time. Codes depend on it, and nothing said so. On the customer's side, the message
  about an unverifiable certificate shows the date and time the computer is set to – the usual reason.
- *Last seen* of devices that are online is stored every 15 minutes, so it is not weeks old after a power failure of the
  server.

### Browser viewer

- Screen with H.264 (WebCodecs) or JPEG, monitor selection, picture quality, 1:1 view, mouse and keyboard, special
  keys. Large images (4K screens, busy keyframes) are sent in parts instead of interrupting the connection. Plugging a
  monitor in or out, or changing its resolution, updates the monitor list; a viewer of a removed monitor switches to the
  primary one. Keys and mouse buttons held while the viewer loses focus (Alt+Tab, another browser tab) are released on
  the remote computer instead of staying pressed, also after a fast drag. A connection
  that silently died (network switch, sleeping laptop) is noticed within about half a minute instead of showing a frozen
  picture, and both viewers reconnect by themselves for up to three minutes. The customer is not asked again, and mouse and
  keyboard work at once: the lost connection kept them for up to 90 seconds.
- Several supporters in one session see who else is there and who has mouse and keyboard, and can take them over with one
  click. Until now only the first one could click and type, and nothing told the others why. The newest window of the same
  supporter gets both by itself, e.g. the desktop viewer opened from the browser.
- Several supporters in one session see the same chat, also what a colleague writes to the customer; they saw only the
  customer's answers. *End session* asks *End for everybody?* then.
- A chat message to a managed device where nobody is logged on vanished without a word. The chat now says that nobody there
  saw it, and a file sent there is refused with that reason instead of "declined".
- A file the customer sends to several supporters goes to each as soon as that one accepts. Before, one who did not answer
  held it up for up to two minutes. The question about an incoming file names the supporter who sends it.
- Buttons for something a supporter may not do on a device (terminal, files, clipboard, special keys) are hidden; they did
  nothing. With view permission only, the viewer says so.
- A session waits three minutes instead of one for a customer's computer that lost its connection – long enough for a
  router or the computer itself to restart (`Mkits__Sessions__SuspendGracePeriod`).
- Chat (the customer sees each supporter's account name, which a viewer cannot change), file transfer both ways,
  clipboard, terminals (user and admin); a command with a flood of output waits for
  the supporter's browser instead of overflowing the relay. A transfer that the other side cancels (also
  after accepting, e.g. disk full) or that a connection loss interrupts is reported as failed on both sides; received
  file names lose control and format characters (a right-to-left override cannot disguise `.exe` as `.pdf`); the
  browser viewer, like the other receivers, asks about at most three offered files at a time and withdraws questions
  left unanswered for two minutes; every chat window keeps the newest 500 lines; the viewers check a JPEG frame's size
  before decoding it and drop impossible sizes; partly
  received files are deleted. File transfers adapt to the slower side's connection instead of overflowing the relay.
  On a slow line the picture, mouse, keyboard and terminals stay usable: a file transfer no longer puts everything else
  up to 16 seconds behind (at 1 Mbit/s), pictures are sent one at a time and, without H.264, in lower quality while the
  screen changes – it becomes sharp once the screen is still –, and an unchanged screen no longer fills the line.
  An offered file that the viewer declines without asking (too large for the browser, or three files already being
  received) is announced in the chat; the browser keeps everything it receives at once within 2 GB of memory.
- A file counts as sent only once the other side verified and stored it (protocol 0.8). A checksum or storage failure
  at the end (disk full on the last write) is reported to the sender as well, instead of the sender showing the file as
  sent – in both viewers and in the agents. A folder with the name of a received file no longer makes the transfer
  fail; the file gets a free name such as `report (1).pdf`.
- A file that changed or vanished on disk after it was chosen fails with a message on both sides, instead of the
  upload stopping silently while the customer's side waited for the rest.
- Before the customer's computer is connected, *Send file*, *Send clipboard*, *Terminal* and the chat say so instead
  of doing nothing – a chosen file used to be dropped without a word.
- Clipboard notes (empty, too large, access denied) appear in the chat; in the status line they replaced *Connected*
  as if the connection had changed, and an empty clipboard sent nothing without a word.
- While connected, the browser asks before the page is closed or reloaded: Ctrl+W, F5 or Back meant for the customer's
  computer (browsers keep these keys for themselves) used to drop the session at once.
- On a touchscreen a drag reaches the remote computer (e.g. to move a window) instead of being taken by the browser
  for scrolling or zooming, which cancelled it.
- In a narrow window (below 800 pixels, e.g. half a laptop screen) the chat moves below the screen instead of
  disappearing – with it went the customer's messages, file offers and received files.
- When the browser cannot decode the agent's H.264 after all (a profile or level its decoder lacks, or a broken
  hardware decoder), the viewer switches to JPEG after three failures instead of staying black.
- *End session* while the connection is lost or dead ends the session after the reconnect; before, the viewer joined it again
  as if nobody had clicked.
- A refusal or the end of the session that arrives behind a few pictures is shown with its reason. Before, the viewer sometimes
  took it for a lost connection and asked the customer again.
- After a network switch the connection is checked at once (up to 90 seconds before), and an attempt to connect that hangs
  is given up after 20 seconds instead of blocking the others.
- When the remote computer has no picture for a while (security prompt, lock screen), the viewers stay on the monitor the
  supporter had chosen, and a session that started without a screen gets H.264 video once there is one.

### Desktop viewer

- **MKITS Viewer** for Windows and Linux (x86_64, arm64), started from the web UI with a one-time `mkits-viewer://`
  link (no separate login), trust prompt per server; screen, input, monitors, quality, special keys, chat, files and
  clipboard (held keys and buttons are released when the window loses focus, as in the browser viewer). Downloads on
  the *Sessions* page and as release assets (ADR-0032).
- A link that expired before the app connected (it lives a minute; the browser's "open the app?" question, a first
  start or the trust question can take longer) offers *Open again* instead of only telling the supporter to go back
  to the web interface.
- A connection that ends during the handshake, or breaks while the viewer answers, is reported as lost (with *Open
  again*), not as an outdated viewer or an invalid link, and never ends the viewer with an exception.
- Before the customer's computer is connected, chat, *Send clipboard* and *Send file* say so instead of doing nothing,
  and an empty clipboard is reported (as in the browser viewer).
- A failed file transfer says why in words the supporter can act on (disk full or no access, damaged on the way, the
  other side stopped answering, the connection was interrupted), in both viewers, instead of an internal code; a
  reason the customer's side sends is never shown as it is.
- In the browser viewer a received file name can no longer change the size shown next to it (a name containing `{1}`
  took the size's place), and file sizes from a gigabyte on read "GB" in all clients ("4 GB", not "4096 MB").
- Scrolling with a touchpad in either viewer moves the remote screen by the distance of the gesture: every tiny
  touchpad event counted as a full wheel notch, so a short swipe scrolled dozens of lines. Mouse wheels scroll as before.
- The mouse's back and forward buttons over the remote screen go only to the customer's computer; in Chrome and Edge they
  also navigated the browser viewer away from the session.
- Text of more than about 16,000 characters pasted into a terminal reaches the shell: it went out as one message above
  the agent's 64 KiB limit and was dropped without a word. It is now sent in pieces.
- *End session* asks for a second click (*Really end?*, five seconds) in both viewers and in the session list: a click by
  mistake ended the session for the customer too, and an ad-hoc code cannot be used again. Revoking an unused code
  stays a single click.
- **Full screen** in both viewers. In Chrome and Edge, all keys then go to the customer's computer – Alt+Tab, the
  Windows key, Ctrl+W, Esc (hold Esc to leave). The browser viewer also offers *PrtScn* and shows the special keys in
  the user's language (*Strg+Alt+Entf*).
- Files can be dragged onto either viewer (up to ten at a time; folders are named as not sendable). A file or link
  dropped on the browser viewer no longer opens in its place and ends the session.
- While the viewer is in the background, its tab or window title counts the customer's chat messages and offered
  files, e.g. *(2)*; the browser tab also names the session (customer label or computer name), so several sessions in
  several tabs can be told apart.
- Both viewers warn 15, 5 and 1 minutes before the server ends a session for its maximum duration, which used to happen
  without a word.
- While the browser tab is hidden or the desktop viewer is minimized, the customer's computer sends one frame a second
  instead of up to 30; back in front, the full rate resumes with a fresh picture.
- After a toolbar button (special keys, 1:1, full screen) the keyboard goes back to the remote screen: the next Enter
  or Space no longer pressed the button again (another Ctrl+Alt+Del).
- The browser viewer reconnects as soon as the network is back instead of after a wait of up to 15 seconds.
- The browser viewer says when the customer's clipboard first arrives, as the desktop viewer does.
- **Type clipboard** in both viewers types your clipboard text key by key on the remote computer – for login screens,
  UAC and other prompts that take no pasted text (up to 4096 characters; a trailing line break is left out so it does
  not submit the form). On Windows customers, line breaks and tabs are typed as the Enter and Tab keys.
- A clipboard held open by another program (Windows) is reported in the desktop viewer instead of failing silently;
  copying the customer's clipboard confirms that it worked.
- *End session* on a dead connection reports it as lost after 8 seconds (up to 90 before), with *Open again*.
- Received files carry Windows' mark for files from the internet, as downloads of the browser viewer do: Windows asks before
  it starts such a program, and Office opens such a document in the protected view.

### Windows client and agent

- Single EXE for ad-hoc sessions (no installation) and as installed service.
- Windows and Linux clients connect only via https (http just for `localhost`); builds for one support provider
  (`MkitsAllowedServers`, `docker build --build-arg MKITS_ALLOWED_SERVERS=…`) accept only its server hosts, so a
  renamed signed client cannot be pointed at another server.
- Screen capture with DXGI Desktop Duplication (GDI fallback), H.264 via Media Foundation, secure desktop and lock
  screen in administrator mode or as service, Ctrl+Alt+Del.
- PowerShell and SYSTEM terminals, files, clipboard; signed automatic updates with rollback.
- After a rejected session code (mistyped, expired, used) the client offers *Enter a new code* – no new download.
- The temporary service of the administrator mode removes itself at the next boot when a reboot or crash left it
  behind; the client is recognized by process id and start time.
- `--uninstall` leaves no program folder behind, also when it runs from that folder (Intune), so a reinstall before the
  next reboot keeps its program.
- An exception no handler caught in a window (a button, a timer) shows a short message and the program goes on, instead
  of WinForms' dialog with a stack trace. One on a background thread still ends the process; the service writes it to
  `agent.log` first.
- UAC prompts, the lock screen and the logon screen are really shown and can be used in administrator mode and on installed
  devices. Windows refused to switch the helper's thread to them once it had captured a picture.
- Without administrator rights, the viewers say after a few seconds that there is no picture while a UAC prompt or the
  lock screen is open, instead of showing the last picture as if nothing happened; afterwards it goes on by itself.
- A helper that hangs or starts slowly no longer holds up the service's connection: it is replaced after 10 seconds, and
  nothing waits longer than 5 seconds for a new one.
- After a change of the resolution the fast capture (DXGI) goes on at once instead of after 10 seconds, and the helper
  notices monitors that are plugged in or out.
- When a click or key goes to a window that Windows protects (a program with administrator rights, while the client runs
  without them), the viewer says so and what helps; before, clicks just did nothing.
- A key or mouse button let go while a UAC prompt or the lock screen appeared no longer stays pressed on the customer's
  computer.
- The supporter's left click is a left click also where the user swapped the mouse buttons; the pointer reaches exactly the
  pixel the supporter points at; *Num Lock* and *Pause* work.
- The computer and its screen stay on while a supporter is connected (and two minutes longer, for a lost connection).
  Before, a computer went to sleep in the middle of a long installation that the supporter only watched.
- Administrator mode of an ad-hoc session works in the Windows session of the customer. When the customer worked over Remote
  Desktop, the supporter saw and controlled the desktop at the physical console instead, possibly another user's.
- Clipboard: a text the customer copied before the session, or before the supporter sent one, is no longer sent when another
  program holds the clipboard at that moment. Copied passwords that a password manager marks as secret are not sent (also on
  Linux). A text from the supporter is tried again while the clipboard is in use.
- Files: a disk without enough space is noticed before the first byte is sent, and both sides say so. Long names in
  scripts such as Chinese or Cyrillic can be stored on Linux.
- Terminals: resizing a terminal whose shell just ended no longer risks a crash; PowerShell and cmd are started from the
  system folder only, never from the folder the client runs in (Downloads). They also open while the user's folder is not
  available (network folder offline).
- Installed agent and administrator mode: mouse and keyboard no longer wait for the picture. On a slow computer, where a
  picture takes a tenth of a second and more, every key press waited for one or two.

### Linux client and agent

- AppImage for ad-hoc sessions and Debian package for the installed agent (x86_64 and arm64).
- X11 and Wayland (portal) capture, input, terminals (user and root), files, clipboard; signed updates.
- H.264 video through the system's GStreamer (`x264enc` or `openh264enc`), JPEG without it; X11 capture through shared memory (MIT-SHM).
- After a rejected session code the graphical client offers *Enter a new code*, the terminal client asks for one.
- A key the supporter holds down repeats at the customer's own rate instead of twice as fast: the X server and Wayland
  applications repeat a held key themselves, so the viewer's repeats are no longer injected on top.
- More keys reach the customer's computer on Windows and Linux: F13–F24, the number pad's `=` and `,`, the Japanese
  conversion keys, and the Windows key from Firefox versions before 118 (`OSLeft`). Before, they were dropped.
- In the terminal client, a request that timed out or was withdrawn says so; the customer's next answer goes to the
  next question, instead of being swallowed by the old one while the new one waited unseen.
- An exception no handler caught on the UI thread is logged and the program goes on (also in the desktop viewer); one on
  a background thread still ends the process.
- When the user of an X11 desktop logs out, the installed agent no longer crashes now and then: it asks the X server for its
  extensions right after connecting (libX11 works with random memory if the X server is gone by then), and it stops
  typing a long text at once when the X server disappears.
- Wayland: when the user stops the sharing in the desktop, or PipeWire crashes, the viewers say that there is no screen instead of
  showing the last picture for ever. After a crash the installed agent opens the screen again for the next supporter who
  connects; a user who declined or stopped the sharing is not asked again in that session.
- Wayland: a supporter's chat messages arrive while the user is still choosing the screen (up to a minute late before), and
  ending the session takes the desktop's dialog away.
- The computer does not go to sleep or blank its screen while a supporter is connected (GNOME, KDE, Cinnamon, MATE, Xfce).
- Installed agent: the session window no longer inherits the access to open root terminals. With it, the logged-on user
  could have typed into an admin terminal that a supporter had open.
- Terminals (Windows and Linux): a program that does not read its input – a large paste into a running command – no longer
  stops mouse, screen and everything else of the session. Closing a terminal does not hold them up either, and a terminal
  ends with its shell even if that left a program in the background.
- X11: *Type clipboard* works. Almost no character arrived, because each one was taken off its key again before the
  application had looked it up. Characters of the keyboard layout are typed with their own keys now, others are put onto
  free ones; Caps Lock does not change them.
- X11: keys and buttons that are held when the user is switched are let go on the desktop that is left; buttons and wheel
  that the user renumbered (left-handed) work as the supporter means them; the mouse no longer waits for the picture.
- X11: *Type clipboard* right after a single key (e.g. Caps Lock), or with many characters the layout does not have,
  lost characters if the application was slow or looked up a key just as the keymap changed. Such text now takes a
  moment longer.
- Wayland: if the session ends at the very moment the desktop opens its sharing dialog, the dialog is closed again.
- On a busy computer, sharing the screen on Wayland or keeping the computer awake could fail because an answer of the
  desktop was lost.
- Installed agent: when the computer is so busy that it does not say in time who is logged on, the agent no longer takes
  that for "nobody" and keeps the picture, the terminals and the file transfers. While nobody is logged on, it asks every two
  seconds instead of with every picture and mouse movement (dozens of processes a second).
- H.264: an encoder that needs more than a second for a picture, because the computer is busy, is no longer given up and
  started again and again; one that did not work at the first try is tried again after five minutes.

### Both installed agents

- Installed agents reconnect as soon as the computer's network changes (Wi-Fi joined, woken up) instead of after a
  wait of up to a minute, so the device shows as online again within seconds.
- A minimized session window comes back to the front when the supporter writes (installed agent on Windows, Linux),
  as the ad-hoc Windows client already did.
- An update download is given up only when it stalls (2 minutes without data, at most 2 hours in all), so a whole fleet
  downloading through a small uplink no longer fails and waits 6 hours.
- A monitor larger than the H.264 encoder supports (Windows: e.g. a 5120×1440 ultrawide; Linux: openh264's limits) is
  sent as JPEG instead of staying black in the browser viewer – in the ad-hoc clients as well.
- Received files go to the Downloads folder the user's file manager shows – also when Windows moved it (OneDrive
  folder backup, folder redirection) or the Linux desktop names it in another language – instead of a new folder
  `Downloads` in the profile (also in the ad-hoc clients and the desktop viewer).
- A file another program still has open for writing (typically a log file) can be sent; it is sent up to the size
  shown when it was offered (also from the desktop viewer).
- A configuration or identity file that exists but cannot be read at the moment (virus scanner, backup) restarts the
  service instead of stopping it for good as "not enrolled".
- Connections and update downloads go through the system's proxy and sign in to it with the account's credentials when
  it asks (NTLM/Kerberos); the administration guide explains the proxy for the services (`HTTPS_PROXY`).
- A connection that breaks during the handshake or while the agent answers (a Pong, a key exchange, a file or chat
  message) counts as lost and is resumed or retried – in these cases it no longer ends the ad-hoc client with an
  exception or stops the service, and the log says the connection ended instead of "PROTOCOL_MISMATCH".
- A chat message the customer writes while no supporter is connected (before the first one joins, or while the
  connection is resumed; also in the ad-hoc clients) is delivered to the next supporter who connects, and the window says so – it used to vanish
  while the window showed it as sent.
- Closing a terminal that is printing, or canceling a file transfer, on a slow line no longer disconnects everybody in the
  session – and no longer takes an installed Windows agent offline until its service is restarted (in the ad-hoc clients
  and the desktop viewer it ended or interrupted the connection).
- *End session* on a connection that just broke is not lost any more: the agent drops the connection after 5 seconds without
  a confirmation and refuses the session when the server resumes it. Before, the supporter was back after the reconnect.
- A session window that hangs no longer blocks the device's connection; it is replaced after 10 seconds.
- A supporter who connected at the very moment the session window started was announced to it twice; on Wayland that reset
  the monitor and picture quality they had chosen.
- Input that takes long – a slow computer, a long text on X11 – no longer holds up everything else of the connection, also
  in the ad-hoc clients: *End session* takes effect at once and stops the typing. If the customer's computer cannot keep up
  with the mouse, the pointer goes straight to the newest place.

### Ad-hoc clients (Windows and Linux)

- They say why they cannot reach the server: the certificate could not be verified (check the date and time) or the
  server cannot be reached (check the internet connection); a session that ended before they got in or could not be
  resumed is explained too, with *Enter a new code*. If the server could not be reached, *Try again* uses the same code.
- *End session* also works while the client is still connecting or reconnecting (the window kept saying "connecting", and
  the Linux terminal client crashed), within 5 seconds on a connection that hangs, and, on Wayland, while the desktop
  still asks which screen to share.
- The questions about an incoming file and a supporter's request close themselves when the supporter leaves. On Windows, a
  question that could not be shown no longer keeps the supporters' input paused, and a long file name is shown with its
  ending.
- The client no longer holds up a shutdown or log-off (often the supporter's own restart). On installed Linux agents, a
  log-off no longer ends the session: it follows the logout, as on Windows.
- Windows: if the session ends while the Windows prompt for administrator rights is open, the helper that starts afterwards
  is stopped at once.
- The file name is parsed without a time limit, which could expire on a busy computer and crash the client at its start.
- *Send file* says when no supporter is connected yet, before a file is chosen, and a failed transfer says why when the
  user can do something about it (disk full or no access, damaged on the way, larger than 4 GB, the other side stopped
  answering, the connection was interrupted) instead of only "not sent".

### Known limitations

- No Android agent yet: it is in development (`android/`) and not part of this release.
- The Windows EXE is not Authenticode-signed unless the operator signs it (SmartScreen warns, ADR-0009).
- The terminal needs Windows 10 1809 / Windows Server 2019 or later (pseudo consoles); on Windows Server 2016 it
  reports that the shell could not be started.
- No external penetration test yet ([security review](https://github.com/MK-ITS/MKITS-SupportSuite/blob/main/docs/security-review.md)).

[Unreleased]: https://github.com/MK-ITS/MKITS-SupportSuite/compare/v0.1.0...HEAD
[0.1.0]: https://github.com/MK-ITS/MKITS-SupportSuite/releases/tag/v0.1.0
