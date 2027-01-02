# Supporter guide

For people who help customers with MKITS Remote Support: starting sessions, working in the viewer, and connecting to
installed devices. Administrators find setup and policies in the [administration guide](administration.md).

You need a user account on your organization's server (your admin creates it) and a current browser (Chrome, Edge,
Firefox or Safari). Sign in at your server's address, e.g. `https://support.example.com/account/login`.

## 1. Help a customer (ad-hoc session)

1. Open **Sessions** and click **New ad-hoc session**. Add a note if you like (ticket number, customer name) and click
   **Create session code**.
2. Tell the customer the 8-digit code, e.g. on the phone. It is valid for **10 minutes**, works **once**, and is shown
   to you only this one time. You can revoke a code you no longer need.
3. The customer opens your server's start page, enters the code and starts the support client (see the
   [customer guide](customer.md)). The client shows your name and your server's address and asks the customer for
   consent.
4. In **Sessions**, click **Open** next to the session; the viewer opens in a new tab (named after your note or the
   customer's computer). The list updates itself, so you see the customer connect. As soon as the customer has
   agreed, you see the screen.
5. **Compare the security code** shown in the viewer's top bar with the one in the customer's window, at least when the
   case is sensitive. If the codes are the same, the connection is end-to-end encrypted between the two of you – not
   even the server can read along. If they differ, end the session.
6. When you are done, click **End session** and, to confirm, **Really end?** within five seconds (the same in the
   session list). The customer can also end it at any time; the client then closes and leaves nothing installed.

Several supporters can work in the same session: Admins can join any session, and a managed device everybody with a
permission for it. The customer sees everybody who is connected. Only one of you can use mouse and keyboard at a time. The
bar at the top says who it is and who else is there; **Take over mouse and keyboard** gives them to you, and your colleague
is told. If you open the session in a second window, the new window has them.
All of you see the whole chat from the moment you joined, also what a colleague writes to the customer – marked *(supporter)*.
A file the customer sends is offered to each of you. **End session** ends it for everybody, and the button then says *End for
everybody?*; to leave only yourself, close the window.

## 2. Working in the viewer

| Tool | What it does |
|---|---|
| **Screen** | Click the screen to control it: mouse, wheel and keyboard go to the remote computer (keyboard layout of the remote side). Your mouse is visible to the customer. The browser keeps Ctrl+W, F5 and Back for itself; while connected it asks before it closes or reloads the page. On a touchscreen, a swipe is a drag on the remote computer. |
| **Monitor** | Choose the monitor if the remote computer has several. |
| **Picture quality** | *Low bandwidth* (10 frames/s) for slow connections, *Balanced* (15 frames/s, default), *Best quality* (30 frames/s, sharper). The viewer uses H.264 video where the browser and the remote computer support it, otherwise single images. |
| **1:1** | Shows the remote screen at its real size and lets you scroll; otherwise it is scaled to the window. |
| **Full screen** | Shows the viewer on the whole screen. In Chrome and Edge, all keys then go to the remote computer – also Alt+Tab, the Windows key, Ctrl+W and Esc; hold Esc (or click *Full screen* again) to leave. |
| **Ctrl+Alt+Del, Win, Alt+Tab, PrtScn** | Key combinations your own computer would otherwise catch. Ctrl+Alt+Del needs administrator mode (ad-hoc) or an installed agent. |
| **Chat** | Text messages with the customer. While the viewer is in the background, the tab (desktop viewer: the window) shows how many messages and offered files arrived, e.g. *(2)*. |
| **Files** | *Send file* – or dragging files onto the viewer, up to ten at a time – offers a file to the customer, who must accept it; it lands in their Downloads folder. It counts as sent once the customer's computer confirmed that it stored the file intact; if it could not (disk full), the transfer is reported as failed. Files the customer sends appear with *Save*. Up to three files are received at once; the browser holds them in memory until saved, so it takes at most 2 GB in all (files up to 4 GB: use the desktop viewer). A file declined for that is announced in the chat. |
| **Clipboard** | *Send clipboard* puts your clipboard text on the remote computer, *Copy customer clipboard* takes theirs (the browser may ask for permission). *Type clipboard* types your clipboard text key by key – for the Windows login screen, UAC prompts and other fields that take no pasted text (up to 4096 characters). Text the customer copies during the session arrives by itself, except passwords that their password manager marks as secret. |
| **Terminal** | A command line on the remote computer (PowerShell on Windows, the login shell on Linux) with the rights of the logged-on user. Several terminals can be open. Windows needs Windows 10 1809 / Server 2019 or later for it; on Windows Server 2016 the terminal says *The shell could not be started*. |
| **Admin terminal** | A command line with administrator rights – SYSTEM on Windows, root on Linux. See below. |

The viewer remembers picture quality and *1:1* in your browser. While its tab is in the background, the remote computer
sends only one picture a second (it saves the customer's connection); back in front, the full rate resumes at once.
A session ends at the server's maximum duration (8 hours unless your administrator changed it); the viewer warns in
the chat 15, 5 and 1 minutes before.

The customer's computer does not go to sleep by itself while you are connected; its user can still lock it or put it to
sleep, and a lock required by the company's policy still comes.

### Administrator rights

- **Ad-hoc sessions (Windows):** the customer can click **Restart with administrator rights** in their window and
  confirm the Windows prompt (UAC). Then you also see and use security prompts, the lock screen and Ctrl+Alt+Del, and
  the *Admin terminal* works. The mode ends with the session. If the customer works over Remote Desktop, you see their
  Remote Desktop session; *Ctrl+Alt+Del* works only at the computer itself.
- **Installed devices:** the *Admin terminal* needs the permission **Admin shell** for the device's group (your admin
  grants it). Without it the request is refused – you never get a weaker shell instead without noticing.

### Desktop viewer (optional)

Instead of the browser you can use the **MKITS Viewer** app on Windows or Linux. Download it at the bottom of
**Sessions** and start it once (Linux: make the AppImage executable first, e.g. `chmod +x MKITS-Viewer-*.AppImage`) –
it registers itself for `mkits-viewer://` links of your user account. From then on, **Desktop viewer** in the session
list or the device list opens the session in the app; there is no separate login, the web UI hands the app a one-time
link.

- The first time the app connects to a server it asks whether you trust it. Only confirm it if you opened the session
  yourself in this server's web UI.
- The app offers screen, mouse and keyboard, monitors, picture quality, full screen, special keys, chat, files (also
  by dragging them onto the window) and clipboard. Terminals and the *1:1* view are only in the browser viewer for now;
  Alt+Tab and the Windows key stay with your own computer there – use the buttons.
- Received files go to your *Downloads* folder after you accepted them.
- If the connection drops, the app connects again by itself for up to three minutes. After that, click **Open again**: your
  browser opens the session's link in the web UI, which starts the
  app with a fresh one-time link (each link works once) and closes the old window. The same helps when the app says the
  link is no longer valid: a link lives a minute, and the browser's question whether to open the app or the first
  start can take longer.

## 3. Installed devices (permanent access)

Computers with the installed agent appear under **Devices**, as far as your groups allow.

1. Pick the device and click **Connect** (it must be online). If a colleague is already connected, **Join session** adds you to that session.
2. Depending on the group's policy the session starts right away, the logged-on user is only informed, or the user is
   asked to agree first (as with an ad-hoc session).
3. You work in the same viewer as above. What you may do – view, control, files, clipboard, terminal, admin terminal –
   depends on your permissions for that group; buttons for things you may not do have no effect.

Nobody logged on? (On Windows this also applies while a user works over Remote Desktop: the agent shows the physical
console, not RDP sessions – signing in there would end that user's RDP connection.) On Windows you see the login screen and can sign in; on Linux you see the login screen if it runs
on X11. Admin terminals work without anybody being logged on (on Linux, every terminal does). Chat, clipboard, file
transfer and, on Windows, normal terminals need a logged-on user: until someone logs on, a terminal reports "could
not be started", a file you send is refused at once, and the chat says that nobody there saw your message (other
supporters in the session do). Once somebody logs on, these work within about 10 seconds,
and the user sees that you are connected (unless the group's policy is *Silent*). The same applies after a user switch:
the window moves to whoever is at the screen now, and terminals and transfers of the previous user end.

## 4. Good practice

- Give codes only to the customer you are talking to, and only when they need it.
- Compare the security code before you handle passwords or sensitive data.
- Tell the customer before you open files or terminals, and end the session as soon as you are done.
- **Recording:** depending on your organization's settings a session is always recorded, never, or you choose – *Record this session* when creating the code, *Connect and record* for installed devices. The customer is told before agreeing; Admins can play recordings back.
- Everything that matters (sessions, consents, file transfers, terminals) is recorded in the audit log.

## 5. Troubleshooting

| Problem | What to do |
|---|---|
| The customer's code is "not valid" or "expired" | Create a new code – codes work once and for 10 minutes (`Mkits__Sessions__CodeLifetime`). If the client is already running, the customer clicks *Enter a new code* there (Linux terminal: types it at the prompt); no new download is needed. |
| The customer's program says the connection is not secure (certificate could not be verified) | The customer's date or time is wrong (old computer, empty clock battery) – the message shows what the computer is set to –, or a company proxy or security software intercepts the connection – fix the clock, or have the customer's IT exclude the support server from inspection. |
| The viewer stays on "Connecting …" | The customer has not started the client or has not agreed yet; ask them. Reload the page if the network was interrupted. |
| "Connection lost – reconnecting …" | Your connection dropped (Wi-Fi switch, laptop asleep). The viewer connects again by itself for up to three minutes; the customer is normally not asked again. Open terminals have ended and must be opened anew. |
| "Your login has ended …" | You logged out (perhaps in another tab), or your password, role or two-factor authentication was changed. The session itself goes on: log in and open it again under *Sessions* or *My devices*; the customer is asked again if the session asks for consent. |
| "Connected, but the customer’s computer offers no picture right now …" | On Windows without administrator rights, a security prompt (UAC) or the lock screen is open: the picture comes back when the customer has answered it; to see and use these screens yourself, ask for *Restart with administrator rights* before. On Linux with Wayland the customer has not chosen a screen yet or has stopped sharing it; or the screen system crashed; or nobody is logged on. Chat still works: ask the customer. If the customer declined or stopped the sharing, only a new session asks again; after a crash, reloading the page is enough. |
| "Windows ignores your clicks and keys in this window …" | The window belongs to a program with administrator rights (Task Manager, an installer); Windows lets only programs with the same rights use it. Ask the customer to choose *Restart with administrator rights*, or to do this step themselves. |
| Picture is choppy | Choose *Low bandwidth*; close other tabs with video. |
| *Admin terminal* "not available" | Ad-hoc: the customer has to restart with administrator rights. Installed device: ask your admin for the *Admin shell* permission. |
| Clipboard buttons do nothing | Your browser blocked clipboard access; allow it for the site. |
