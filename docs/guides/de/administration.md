# Administrationshandbuch

> 🇬🇧 English version: [../en/administration.md](../en/administration.md)

Für Betreiber und Admins eines MKITS-SupportSuite-Servers. Installation: [installation.md](installation.md).

> **Projektstand (0.1.0-dev):** Dieses Handbuch beschreibt das Zielverhalten, damit Betreiber vorausplanen können. Die Statusspalte in Abschnitt 1 zeigt, was heute schon verfügbar ist.

## 1. Funktionsstand

| Bereich | Status |
|---|---|
| Server-Container, nginx-Einrichtung, Health-/Versions-Endpunkt, Konfigurationsprüfung | ✅ verfügbar |
| Sicherheits-Header, vertrauenswürdige Reverse Proxys, Datenverzeichnis, Lokalisierung (DE/EN) | ✅ verfügbar |
| Ersteinrichtung, Anmeldung, Benutzer, Rollen, Zwei-Faktor (TOTP), Profil/Sprache | ✅ verfügbar |
| IP-Sperren, Allow-/Deny-Listen, Audit-Log mit Integritätsprüfung, E-Mail-Benachrichtigungen (Admin-Oberfläche) | ✅ verfügbar |
| Adhoc-Sitzungen: Codes, Kundenportal, Windows-Client mit Zustimmung, Browser-Viewer (Bildschirm, Eingabe, Chat, Dateien, Zwischenablage, Shell), Administrator-Modus | ✅ verfügbar (Meilenstein M1) |
| Gerätegruppen, Berechtigungen, Registrierungstokens, Geräteliste, Supporter-Seite *Geräte* | ✅ verfügbar |
| Windows-Agent als Dienst (unbeaufsichtigter Zugriff, Zustimmungsrichtlinien, Sitzungsfenster mit Chat/Dateien/Zwischenablage/Shell) | ✅ verfügbar (siehe §5.2) |
| H.264-Video (Browser mit WebCodecs), DXGI-Bildschirmaufnahme unter Windows, Qualitätsstufen und 1:1-Ansicht im Viewer | ✅ verfügbar (Linux-Agents: H.264, wenn GStreamer mit `x264enc` oder `openh264enc` installiert ist, sonst JPEG) |
| Admin-Terminal (SYSTEM/root) mit eigener Berechtigung *Admin-Shell* | ✅ verfügbar (installierte Agents; ad hoc im Administratormodus) |
| Rate-Limits, Prometheus-Metriken (`/metrics`), Agent-Protokoll mit Log-Level | ✅ verfügbar (siehe §10, §12) |
| Agent-Auto-Update (signiert) | ✅ verfügbar, sobald der Release-Schlüssel eingerichtet ist |
| MSI-Paket | ✖ nicht geplant – die EXE installiert sich selbst (ADR-0024) |
| Linux-Adhoc-Client (AppImage für x86_64 und arm64; X11- und Wayland-Desktops – unter Wayland fragt der Desktop, welche Bildschirme freigegeben werden): Bildschirm, Eingabe, Chat, Dateien, Zwischenablage, Terminal | ✅ verfügbar |
| Dauerhafter Linux-Agent (systemd-Dienst, .deb; Bildschirm/Eingabe auf X11- und Wayland-Desktops, root-Shell mit *Admin-Shell*) | ✅ verfügbar (siehe §5.2) |
| Desktop-Viewer (Windows, Linux), Sitzungsaufzeichnung | ✅ verfügbar (Aufzeichnungen siehe §9) |
| Android-Agent | 🔜 in Entwicklung, nicht Teil des ersten Releases |

## 2. Grundbegriffe

**Rollen**

| Rolle | Darf |
|---|---|
| Guest (nicht angemeldet) | Kundenportal öffnen, Sitzungscode eingeben, Client herunterladen und Hilfe erhalten |
| User | alles wie Guest, zusätzlich anmelden, Adhoc-Sitzungen anlegen und sich als Supporter auf Geräte der freigegebenen Gruppen aufschalten |
| Admin | alles wie User, zusätzlich Benutzer, Gerätegruppen, dauerhafte Geräte, Richtlinien, IP-Sperren, Einstellungen, Audit-Log und Aufzeichnungen verwalten |

**Sitzungsarten**

- **Adhoc:** Ein Supporter legt eine Sitzung an und nennt dem Kunden einen 8-stelligen Code. Der Kunde gibt ihn im Portal ein, startet den heruntergeladenen Client und stimmt der Verbindung zu. Es bleibt nichts installiert.
- **Dauerhaft:** Auf einem Gerät ist ein Agent installiert und einer **Gerätegruppe** zugeordnet. Berechtigte Supporter können sich jederzeit gemäß der **Zustimmungsrichtlinie** der Gruppe aufschalten. Die Einstellung **Aufzeichnung** der Gruppe entscheidet, ob ihre Sitzungen aufgezeichnet werden: *Aus*, *Optional* (der Supporter wählt *Verbinden und aufzeichnen*) oder *Immer*.

**Zustimmungsrichtlinien** (je Gerätegruppe): *Fragen* (Benutzer am Gerät muss zustimmen), *Hinweis* (nur Banner), *Still* (keine Abfrage – nur wo rechtlich zulässig, z. B. unbeaufsichtigte Server). Adhoc-Sitzungen verwenden immer *Fragen*. Ein sichtbares Banner und die Schaltfläche *Sitzung beenden* sind am Endgerät immer vorhanden. Eine geänderte Richtlinie gilt für jede Sitzung, die danach beginnt; laufende Sitzungen behalten ihre.

**Sicherheitsmodell in einem Satz:** Der gesamte Verkehr läuft über HTTPS/WSS 443 durch Ihren Server, die Sitzungsinhalte sind zwischen Agent und Viewer Ende-zu-Ende-verschlüsselt, sodass der Server sie nicht lesen kann – außer bei Sitzungen, die Sie ausdrücklich aufzeichnen (allen Beteiligten angekündigt).

## 3. Erste Anmeldung und Zwei-Faktor-Anmeldung

1. Ersten Admin mit dem Setup-Token anlegen (Installationsanleitung, Abschnitt 7).
2. QR-Code mit einer Authenticator-App scannen (z. B. Microsoft Authenticator, Aegis, 2FAS) und die **Wiederherstellungscodes** sicher aufbewahren. Neue Wiederherstellungscodes (Seite *Zwei-Faktor-Anmeldung*) erfordern einen aktuellen Authenticator-Code oder einen der bisherigen Wiederherstellungscodes.
3. Oberflächensprache (Deutsch/Englisch) im Profil wählen. Ohne Profileinstellung gilt die Browsersprache.

## 4. Benutzer

*Administration → Benutzer*

- **Benutzer anlegen:** Benutzername, E-Mail, Anzeigename (wird Kunden im Zustimmungsdialog angezeigt), Rolle, Sprache. Der Server erzeugt ein Startpasswort, das **einmalig** angezeigt wird – sicher weitergeben; der Benutzer ändert es unter *Mein Konto*.
- **Bearbeiten:** ändert Benutzername, E-Mail-Adresse und Anzeigename; der Benutzer bleibt angemeldet. Für die nächste Anmeldung gilt der neue Benutzername. In einer laufenden Sitzung sieht der Kunde weiter den Namen, der ihm bei der Zustimmung gezeigt wurde.
- **Passwort zurücksetzen:** erzeugt ein neues Passwort (einmalig angezeigt) und entsperrt das Konto. Wer mit dem alten angemeldet ist, verliert den Zugriff: Seiten innerhalb einer Minute, Verbindungen zu laufenden Sitzungen sofort.
- **2FA zurücksetzen:** entfernt den Authenticator; Admins müssen ihn bei der nächsten Anmeldung neu einrichten. Alle bestehenden Anmeldungen des Benutzers werden innerhalb einer Minute beendet, seine Verbindungen zu laufenden Sitzungen sofort.
- **Zum Admin / zum User machen:** ändert die Rolle; der Benutzer muss sich neu anmelden und laufende Sitzungen neu öffnen.
- Das eigene Konto kann nicht deaktiviert, herabgestuft oder gelöscht werden, und der letzte aktive Admin ist geschützt.
- **Selbst ausgesperrt?** Kann kein anderer Admin Ihr Konto zurücksetzen (Passwort vergessen, Authenticator und Wiederherstellungscodes verloren, gesperrt oder deaktiviert), führen Sie auf dem Server aus: `sudo docker compose exec server dotnet MKITS.SupportSuite.Server.dll recover-admin <Ihr Benutzername>`. Der Befehl gibt ein neues Passwort aus (einmalig angezeigt), entsperrt und aktiviert das Konto und entfernt die Zwei-Faktor-Authentifizierung: Melden Sie sich an, richten Sie sie neu ein und ändern Sie das Passwort. Er funktioniert nur für Admin-Konten. Er wird im Audit-Log als `user.recovered` vermerkt, und alle Admins erhalten eine E-Mail. Ist Ihre Adresse nach vielen Fehlversuchen per IP gesperrt, tragen Sie sie in `Mkits__IpBan__AllowList__0` ein oder warten Sie das Ende der Sperre ab.
- **Bestätigung mit dem zweiten Faktor:** Änderungen an Zugriffen fragen vorher den aktuellen Authenticator-Code (oder einen Wiederherstellungscode) ab – Benutzer (anlegen, bearbeiten, deaktivieren, löschen, Rolle, Passwort oder 2FA zurücksetzen), Geräte und Gruppen (freigeben, deaktivieren, entfernen, verschieben, Berechtigungen, Zustimmungsrichtlinie, Registrierungstoken) und IP-Sperren (aufheben, Erlaubnis- und Sperrlisten). Eine Bestätigung gilt im selben Browser-Tab 10 Minuten für weitere Änderungen; falsche Codes zählen wie fehlgeschlagene Anmeldungen (Kontosperre, IP-Sperre). Das schützt einen unbeaufsichtigten Admin-Bildschirm und ein gestohlenes Anmelde-Cookie.
- **Benutzer deaktivieren:** sperrt die Anmeldung sofort und entfernt den Benutzer aus allen Sitzungen, mit denen er verbunden ist (die Kundenseite sieht ihn gehen). Noch geöffnete Seiten zeigen nach wenigen Sekunden keine Sitzungen und Geräte mehr. Sitzungscodes, die noch kein Kunde benutzt hat, werden ungültig. Die Audit-Historie bleibt erhalten.
- **Benutzer löschen:** entfernt das Konto mit Passwort, zweitem Faktor und Berechtigungen endgültig und den Benutzer aus allen Sitzungen, mit denen er verbunden ist; unbenutzte Codes werden ungültig. Beendete Sitzungen, Aufzeichnungen und das Audit-Log bleiben bis zum Ende ihrer Aufbewahrungsfrist erhalten (Abschnitt 11); das Audit-Log zeigt den Benutzernamen mit *(gelöscht)*. Widerrufen Sie Registrierungstoken, die die Person kannte. Kommt jemand vielleicht zurück, deaktivieren Sie das Konto stattdessen.
- **Was mit einer Anmeldung endet:** Abmelden, Ändern des Passworts und Einrichten der Zwei-Faktor-Anmeldung beenden auch die Viewer, die mit den betroffenen Anmeldungen geöffnet wurden – im Browser und im Desktop-Viewer. Die Sitzung selbst läuft weiter; nach dem Anmelden kann der Supporter sie wieder öffnen.
- **2FA-Richtlinie:** Pflicht für Admins (Admin-Seiten sind ohne sie nicht erreichbar); User können sie unter *Mein Konto* aktivieren. Um sie auch für User vorzuschreiben, `Mkits__Security__RequireTwoFactorForUsers=true` setzen: User ohne 2FA werden dann nach der Anmeldung zur Einrichtung geleitet und können Sitzungen und Geräte erst danach nutzen.
- **Passwörter:** mindestens 12 Zeichen, keine Zeichenklassen-Vorgaben (lange Passphrasen sind besser). Nach 10 Fehlversuchen wird ein Konto für 15 Minuten gesperrt (zusätzlich zu IP-Sperren).

## 5. Geräte und dauerhafter Zugriff

### 5.1 Gerätegruppen

*Geräteverwaltung* (`/admin/devices`) – typischerweise eine Gruppe je Kunde oder Standort.

| Einstellung | Bedeutung |
|---|---|
| Zustimmung des Benutzers am Gerät | **Jedes Mal fragen** (Ja/Nein-Meldung am Gerät; niemand angemeldet → abgelehnt), **Nur benachrichtigen** (Meldung ohne Rückfrage), **Still** (nichts – nur wo rechtlich zulässig, z. B. unbeaufsichtigte Server) |
| Neue Geräte benötigen Freigabe | neue Geräte warten auf Freigabe, bis ein Admin sie freigibt |
| Berechtigungen | je User: Ansehen, Steuern, Dateien, Shell, Admin-Shell, Zwischenablage (jede Berechtigung schließt Ansehen ein, *Admin-Shell* auch Shell; Admins haben immer alle). Server und Agent setzen sie pro Funktion durch. Wird eine Berechtigung entzogen (oder die Admin-Rolle, oder das Gerät in eine andere Gruppe verschoben), wird auch ein Supporter, der gerade in einer Sitzung mit dem Gerät ist, entfernt; er kann mit dem Verbleibenden wieder beitreten. **Admin-Shell** öffnet Kommandozeilen als SYSTEM (Windows) bzw. root (Linux) – volle Kontrolle über das Gerät; unter Linux ist jede Shell des installierten Agents eine root-Shell und braucht sie (ADR-0029). Sparsam vergeben. |

### 5.2 Geräte registrieren

In der Gruppe ein **Registrierungstoken** erzeugen (Gültigkeit, Anzahl Geräte). Es wird **einmalig** zusammen mit dem Installationsbefehl angezeigt. Dann:

- **Windows** (10 / Server 2016 oder neuer, x64): `MKITS-Agent.exe` herunterladen (Link beim Token) und in einer **Administrator**-Eingabeaufforderung oder per Softwareverteilung / RMM-Werkzeug ausführen:
  `MKITS-Agent.exe --install --server https://support.example.com --token <token>`
  Der Agent installiert sich nach `%ProgramFiles%\MKITS-SupportSuite\Agent`, richtet den Dienst **MKITS SupportSuite Agent** ein (automatischer Start, Neustart bei Fehlern) und registriert sich. Identität und Einstellungen liegen DPAPI-geschützt in `%ProgramData%\MKITS-SupportSuite\agent` (nur SYSTEM und Administratoren); dort liegt auch das Protokoll `agent.log`. Ein erneutes `--install` aktualisiert den Agent und behält die Identität (`--reenroll` erzwingt eine neue Registrierung, dann ist ein Token nötig). Entfernen mit `MKITS-Agent.exe --uninstall`. **Updates:** Installierte Agents aktualisieren sich selbst vom Server (Prüfung alle paar Stunden, nur außerhalb von Sitzungen), sobald Ihr Server ein neueres Image verwendet – vorausgesetzt, das Image ist mit dem Release-Schlüssel des Projekts signiert (ADR-0023); andernfalls `--install` mit der neuen EXE erneut ausführen. Verbindet sich die neue Version nicht binnen drei Minuten mit dem Server, wird die vorherige wiederhergestellt und diese Version einen Tag lang übersprungen (ADR-0036; siehe `agent.log`).
  Bildschirm, Maus und Tastatur funktionieren auch am Anmeldebildschirm, auf dem Sperrbildschirm und bei UAC-Abfragen (inklusive Strg+Alt+Entf). Ist ein Benutzer angemeldet, erscheint für die Dauer einer Sitzung ein Sitzungsfenster (bei *Still* verborgen): Chat, Dateiübertragung, Zwischenablage und Shell laufen dort mit den Rechten **dieses Benutzers**. Ohne angemeldeten Benutzer stehen nur Bildschirm und Eingabe zur Verfügung. Der Agent zeigt nur die **physische Konsolensitzung** (ADR-0001), keine Remotedesktop-Sitzungen (RDP): Auf einem Server, der per RDP genutzt wird, oder einem Terminalserver sieht der Supporter den Anmeldebildschirm der Konsole, nicht die Desktops der RDP-Benutzer – nutzen Sie dort das **Admin-Terminal** (Berechtigung *Admin-Shell*; ein normales Terminal braucht einen an der Konsole angemeldeten Benutzer). Auf einem Windows-Client übernimmt eine RDP-Verbindung die Konsole: Solange sie besteht, sieht der Supporter den Anmeldebildschirm, und eine Anmeldung dort beendet die Verbindung des RDP-Benutzers.

#### Massenverteilung (Intune, GPO, RMM)

Es gibt kein MSI-Paket (ADR-0024); die EXE installiert sich selbst. Verwenden Sie ein Token mit kurzer Gültigkeit und begrenzter Anzahl Geräte – Verteilungskonfigurationen sind für andere Administratoren (Intune) bzw. alle Domänenbenutzer (SYSVOL) lesbar. Für breite Rollouts *Neue Geräte benötigen Freigabe* aktivieren. Das Token danach widerrufen.

- **Intune (Win32-App):** `MKITS-Agent.exe` mit dem *Microsoft Win32 Content Prep Tool* verpacken.
  Installationsbefehl: `MKITS-Agent.exe --install --server https://support.example.com --token <token>` (Installationsverhalten: *System*).
  Deinstallationsbefehl: `"%ProgramFiles%\MKITS-SupportSuite\Agent\MKITS-Agent.exe" --uninstall`.
  Erkennungsregel: Datei `%ProgramFiles%\MKITS-SupportSuite\Agent\MKITS-Agent.exe` vorhanden.
- **GPO (Computer-Startskript):** `MKITS-Agent.exe` auf eine für *Domänencomputer* lesbare Freigabe legen und ein Startskript hinzufügen:
  ```bat
  sc query MKITSAgent >nul 2>&1 || "\\fileserver\deploy$\MKITS-Agent.exe" --install --server https://support.example.com --token <token>
  ```
- **RMM / Softwareverteilung:** den Installationsbefehl als SYSTEM oder Administrator ausführen.

Exit-Codes: `0` OK, `2` ungültige Argumente, `5` nicht als Administrator, `6` Dienstfehler, `7` Dateifehler. Details stehen in `%ProgramData%\MKITS-SupportSuite\agent\agent.log`.

**Protokollumfang:** Das Agent-Protokoll enthält Verbindungen, Registrierung, Sitzungen, das Kommen und Gehen von Supportern (mit ihren Berechtigungen) und Zustimmungsentscheidungen – niemals Tokens, Codes oder Sitzungsinhalte. Für mehr Details `"LogLevel": "Debug"` in der Agent-Konfiguration ergänzen (`agent.json` im Datenordner unter Windows, `/etc/mkits-agent/agent.json` unter Linux) und den Dienst neu starten; `"Warning"` protokolliert nur Probleme. Eine Neuinstallation behält die Einstellung.

- **Linux** (Debian 12+, Ubuntu 22.04+; x86_64 oder arm64, z. B. Raspberry Pi OS 64-bit): `mkits-agent_amd64.deb` bzw. `mkits-agent_arm64.deb` herunterladen (Links beim Token) und als root ausführen:
  ```bash
  sudo apt install ./mkits-agent_amd64.deb   # bzw. ./mkits-agent_arm64.deb
  sudo mkits-agent --install --server https://support.example.com --token <token>
  ```
  Das Paket installiert den Agent nach `/opt/mkits-agent` und den systemd-Dienst **mkits-agent** (Start beim Booten, Neustart bei Fehlern); `--install` speichert Server und Token und registriert das Gerät. Konfiguration (`/etc/mkits-agent`) und Identität (`/var/lib/mkits-agent`) sind nur für root lesbar; das Token wird nach der Registrierung gelöscht. Log: `journalctl -u mkits-agent`. `--reenroll` erzwingt eine neue Registrierung, `sudo mkits-agent --uninstall` trennt das Gerät, `sudo apt purge mkits-agent` entfernt alles. **Updates:** wie unter Windows aktualisieren sich installierte Agents selbst vom Server (signiertes Paket, nur außerhalb von Sitzungen; Log: `journalctl -u 'mkits-agent-update-*'`) – vorausgesetzt, das Image ist mit dem Release-Schlüssel des Projekts signiert (ADR-0023). Verbindet sich die neue Version nicht binnen drei Minuten mit dem Server, wird der vorherige Programmordner wiederhergestellt und diese Version einen Tag lang übersprungen (ADR-0036; `dpkg` zeigt bis zum nächsten Update die neue Version an). Andernfalls das neuere Paket manuell installieren (`sudo apt install ./mkits-agent_amd64.deb`); der Dienst startet damit neu.
  Bildschirm, Maus und Tastatur funktionieren, solange ein Benutzer angemeldet ist – unter **X11** direkt (folgt Ab-/Anmeldungen und Benutzerwechseln), unter **Wayland** (GNOME, KDE) über das Bildschirmfreigabe-Portal des Desktops: Beim ersten Mal muss der angemeldete Benutzer Freigabe und Fernsteuerung im Dialog des Desktops erlauben; der Agent merkt sich die Erlaubnis, soweit der Desktop das unterstützt (sonst erscheint der Dialog bei jeder Sitzung – unbeaufsichtigter Zugriff unter Wayland hängt daher vom Desktop ab). Der **Anmeldebildschirm** funktioniert, wenn er unter X11 läuft (LightDM, SDDM, GDM mit deaktiviertem Wayland): Ist niemand angemeldet, sieht und steuert der Supporter ihn, z. B. um sich anzumelden (die Zustimmungsrichtlinie *Jedes Mal fragen* wird dort abgelehnt – es ist niemand angemeldet, den man fragen könnte). Der Wayland-Anmeldebildschirm von GDM (Standard) bietet keinen Zugang. Das Sitzungsfenster (Chat, Dateien, Zwischenablage; bei *Still* unsichtbar) läuft mit den Rechten des angemeldeten Benutzers. **Die Remote-Shell läuft als root** – auf Servern ohne Desktop ist sie das wichtigste Werkzeug. Sie erfordert deshalb die Berechtigung *Admin-Shell* – *Shell* allein öffnet auf einem Gerät mit installiertem Linux-Agent keine Shell (ADR-0029; Adhoc-Sitzungen erlauben mit *Shell* weiterhin Benutzer-Shells); vergeben Sie *Admin-Shell* nur an Personen, die das Gerät administrieren dürfen. Ohne grafische Sitzung wird *Jedes Mal fragen* abgelehnt (niemand zum Fragen da); für Server *Nur benachrichtigen* oder *Still* verwenden.
  Exit-Codes: `0` OK, `2` ungültige Argumente, `5` nicht root, `6` systemd-Fehler, `7` Dateifehler (oder Paket fehlt).
- **Android:** in Entwicklung (Phase 12), nicht Teil des ersten Releases; die App wird noch nicht zum Download angeboten.

Tokens werden nur als Hash gespeichert und können widerrufen werden. Nach einem Rollout Tokens widerrufen.

*Geräte* zeigt außerdem **unbekannte Computer**: installierte Agents, die in der letzten Stunde abgewiesen wurden, weil es ihr Gerät hier nicht gibt – es wurde entfernt, der Agent blieb aber installiert, oder es wurde erst nach der Sicherung registriert, die eingespielt wurde. Namen und Versionen sind Angaben der Computer, nichts davon ist geprüft.

**Netze mit Web-Proxy:** Agents und Clients verbinden sich wie der Browser über den Proxy des Systems und melden sich, wenn er es verlangt, mit dem Windows-Konto an (NTLM/Kerberos). Der Proxy muss WebSockets zu Port 443 durchlassen (`CONNECT`-Tunnel) und darf TLS nicht aufbrechen – sonst meldet der Client, das Zertifikat des Servers habe nicht geprüft werden können. Der Adhoc-Client verwendet die Proxy-Einstellungen des Kunden. Der **installierte Agent läuft als Dienst** und sieht keine Benutzereinstellungen: Setzen Sie den Proxy rechnerweit – Windows: `setx /M HTTPS_PROXY http://proxy.example.com:3128`, danach den Dienst *MKITS SupportSuite Agent* neu starten (am Proxy meldet sich dann das Computerkonto an, falls er eine Anmeldung verlangt); Linux: `sudo systemctl edit mkits-agent`, `[Service]` und `Environment=HTTPS_PROXY=http://proxy.example.com:3128` eintragen, danach `sudo systemctl restart mkits-agent`. Updates werden über denselben Proxy geladen.

### 5.3 Geräte verwalten

Ein neues Gerät trägt seinen Computernamen (z. B. `DESKTOP-8F3K2L1`); mit *Umbenennen* geben Sie ihm einen Namen, den Ihre Supporter erkennen. Er bleibt, wenn sich der Computer neu verbindet oder aktualisiert. Die Geräteliste zeigt Gruppe, Betriebssystem, Agent-Version, zuletzt gesehen (wann die letzte Verbindung endete; ein verbundenes Gerät wird als online angezeigt) und letzte IP; sie lässt sich nach Name, Gruppe, System, Version oder Adresse durchsuchen und nach Status filtern. Ein Hinweis darüber zählt die Geräte, die auf Freigabe warten, und zeigt sie mit einem Klick. Aktionen: freigeben, in eine andere Gruppe verschieben, deaktivieren (beendet eine laufende Sitzung und trennt das Gerät), entfernen (Agent muss neu registriert werden). Supporter sehen die Geräte, auf die sie Zugriff haben, unter **Geräte** (`/devices`) mit dem Online-Zustand und verbinden sich dort oder treten einer laufenden Sitzung bei.

**Geklonte Maschinen:** Die Identität des Agents (sein Geräteschlüssel) liegt auf der Maschine. Eine VM oder ein Festplatten-Image, das *nach* der Registrierung geklont wird, trägt dieselbe Identität; beide Kopien erscheinen als ein Gerät, das zwischen ihnen wechselt (die ältere Verbindung wartet fünf Minuten, bevor sie es erneut versucht; das Server-Log meldet „connected again … cloned?“). Erst klonen, dann jede Maschine einzeln registrieren – oder auf einem Klon, der nach der Registrierung entstand, die Daten des Agents entfernen und ihn mit einem neuen Token registrieren.

**Adresse des Servers ändern:** Installierte Agents behalten die Adresse, mit der sie installiert wurden, und erfahren eine neue nicht von selbst – auch ein Update ändert sie nicht. Legen Sie den endgültigen Hostnamen fest, bevor Sie Agents verteilen. Muss er sich später ändern:
- Bedienen Sie beide Namen, solange Agents den alten noch verwenden: Beide DNS-Einträge zeigen auf den Server, nginx führt beide in `server_name` in **beiden** `server`-Blöcken von `/etc/nginx/sites-available/mkits.conf` (`server_name neu.example.com alt.example.com;` – sonst können Anfragen an den neuen Namen in einer anderen oder der Standard-Site landen), und das TLS-Zertifikat deckt beide ab (`sudo certbot --nginx -d neu.example.com -d alt.example.com`, danach `sudo nginx -t && sudo systemctl reload nginx`). Agents und Links mit dem alten Namen funktionieren weiter. Benutzer melden sich unter dem neuen Namen erneut an (die Anmeldung ist an den Hostnamen gebunden).
- Stellen Sie jedes Gerät auf den neuen Namen um, indem Sie den Installationsbefehl mit der neuen Adresse und **ohne** Token erneut ausführen – das Gerät behält seine Identität, Gruppe und Berechtigungen: `MKITS-Agent.exe --install --server https://neu.example.com` (Windows, als Administrator; auch über Ihre Softwareverteilung) oder `sudo mkits-agent --install --server https://neu.example.com` (Linux). Setzen Sie danach die öffentliche Adresse auf den neuen Namen (`MKITS_PUBLIC_BASE_URL` in `.env`, also `Mkits__PublicBaseUrl`) und starten Sie den Container neu (`sudo docker compose up -d`).
- Entfernen Sie den alten Namen erst, wenn ihn kein Gerät mehr verwendet (die Geräteliste zeigt, wann jedes zuletzt online war).
- Agents, die für bestimmte Server gebaut wurden (`MkitsAllowedServers`, signierte Release-Builds), akzeptieren nur diese Hosts: Der neue Name muss dazugehören, sonst verweigern sie die Verbindung (`Error_ServerNotAllowed`).
- Der Umzug auf eine *andere* Server-Installation (eine neue Datenbank) ist keine Adressänderung: Dort sind die Geräte unbekannt und müssen mit einem Token des neuen Servers neu registriert werden (`--reenroll`).

## 6. Ablauf Adhoc-Support

Die Schritt-für-Schritt-Anleitungen für den Alltag sind das [Handbuch für Supporter](supporter.md) und die
[Anleitung für Kunden](customer.md) (zum Weitergeben an Kunden). Kurz:

1. *Sitzungen → Neue Ad-hoc-Sitzung*, optional eine Notiz (z. B. Ticketnummer), *Sitzungscode erstellen*. Der Code
   gilt 10 Minuten, einmal, und wird nur einmal angezeigt; nicht mehr benötigte Codes lassen sich widerrufen.
2. Der Kunde öffnet `https://support.example.com`, gibt den Code ein, lädt den Client herunter und startet ihn
   (Windows-EXE, Linux-AppImage); er zeigt Namen des Supporters und Serveradresse und fragt um Zustimmung.
3. Der Supporter öffnet die Sitzung im Browser und vergleicht – bei sensiblen Fällen – den 6-stelligen
   **Sicherheitscode** mit dem Kunden: Er beweist, dass niemand (auch kein kompromittierter Server) dazwischensitzt.
4. Werkzeuge: Monitor, Bildqualität, 1:1-Ansicht, Strg+Alt+Entf/Win/Alt+Tab, Chat, Dateien, Zwischenablage,
   Terminals; unter Windows kann der Kunde *Mit Administratorrechten neu starten* (UAC) – für Sicherheitsabfragen, den
   Sperrbildschirm und das Admin-Terminal.
5. Das Beenden der Sitzung schließt den Client; es bleibt nichts installiert.

## 7. Sicherheitsverwaltung

### 7.1 IP-Sperren

Fehlgeschlagene Anmeldungen, falsche 2FA-Codes, falsche Sitzungscodes (nicht ein bereits verwendeter Code – ein Kunde, der den Client zweimal startet oder den Code erneut eingibt, erhält stattdessen einen Hinweis), unbekannte Registrierungs-Tokens und ungültige Gerätesignaturen werden je IP-Adresse gezählt (IPv6 je /64-Netz). Standard: **5 Fehlversuche innerhalb von 10 Minuten → 7 Tage gesperrt.** Eine Sperre blockiert alles von dieser Adresse – auch die installierten Agents und Supporter dahinter.

Eine gesperrte Person sieht im Browser eine Seite *Zugriff gesperrt* mit ihrer Adresse (ohne Grund und Dauer), damit ein Kunde sie Ihnen vorlesen kann; suchen Sie diese Adresse auf der Seite *IP-Sperren*.

Ein echter Registrierungs-Token, der abgelaufen, widerrufen oder aufgebraucht ist, wird **ohne Zählung** abgewiesen: Eine Verteilung, die nach dem Widerruf ihres Tokens weiterläuft (eine Intune-Zuweisung, ein GPO-Startskript auf neuen Computern), würde sonst nach fünf Geräten das Büro Ihres Kunden sperren. Das Server-Log nennt den Token und seine Gruppe (*Enrollment from … refused: enrollment token … is revoked*); erstellen Sie einen neuen Token, wenn diese Geräte sich registrieren sollen.

*IP-Sperren* (obere Navigation): aktive Sperren ansehen (die neuesten 200; nach einer IP-Adresse suchen, um die Sperre zu finden, die sie abdeckt – auch das /64 einer IPv6-Adresse –, oder nach Text), Sperre aufheben (alle aktiven Sperren dieses Netzes), Netz manuell sperren (Dauer in Tagen, 0 = dauerhaft), Allow- und Deny-Einträge pflegen. Einträge aus der Konfiguration werden schreibgeschützt angezeigt.

- **Allow-Liste:** Netze, die nie gesperrt werden (z. B. Ihr Büro). Keine Netze eintragen, die Sie nicht kontrollieren.
- **Deny-Liste:** Netze, die immer abgewiesen werden.
- Eine Sperre, ein Deny-Eintrag oder das Entfernen eines Allow-Eintrags, die die Adresse sperren würden, von der aus Sie gerade arbeiten, wird abgelehnt.

Jede Sperre und Entsperrung wird im Audit-Log festgehalten; Admins können per E-Mail benachrichtigt werden (Abschnitt 8).

### 7.2 Vertrauen in den Reverse Proxy

Der Server übernimmt Client-IP-Adressen nur von den in `Mkits__ReverseProxy__*` eingetragenen Proxys (Installationsanleitung, Abschnitt 8). Nach der Installation prüfen, dass das Audit-Log echte Client-IPs zeigt und nicht `172.30.80.1`.

### 7.3 Empfehlungen

- Anzahl der Admins klein halten; nur personenbezogene Konten verwenden.
- Zustimmungsrichtlinie *Still* nur für unbeaufsichtigte Server und nur wo rechtlich zulässig (Benutzer informieren, Betriebsrat).
- Audit-Log regelmäßig prüfen und die Integritätsprüfung ausführen.
- Host aktuell halten (`unattended-upgrades`) und MKITS zeitnah aktualisieren.
- Datenvolume täglich auf eine andere Platte sichern (`mkits-backup.sh`, Installationshandbuch § 10); Sicherungen schützen (sie enthalten Schlüssel).

## 8. E-Mail-Benachrichtigungen

Einrichtung über Umgebungsvariablen; *Einstellungen* (obere Navigation) zeigt die wirksamen Werte und sendet Ihnen eine Test-E-Mail:

```ini
Mkits__Smtp__Host=smtp.example.com
Mkits__Smtp__Port=587
Mkits__Smtp__Security=StartTls        # StartTls | SslOnConnect | None
Mkits__Smtp__UserName=mkits@example.com
Mkits__Smtp__Password=…               # besser: Docker-Secret / .env mit chmod 600
Mkits__Smtp__From=MKITS Support <mkits@example.com>
```

Benachrichtigungen gehen an jeden aktiven Admin mit E-Mail-Adresse, in dessen Oberflächensprache. Derzeit: automatische IP-Sperren, Geräte, die auf Freigabe warten (höchstens eine E-Mail pro 10 Minuten mit der Zahl aller wartenden Geräte – ein Rollout verschickt nicht Hunderte), eine fehlgeschlagene Integritätsprüfung des Audit-Logs (täglich geprüft, siehe Abschnitt 9), ein fast volles Daten-Volume (höchstens einmal am Tag, siehe Abschnitt 9), ein TLS-Zertifikat, das in weniger als `Mkits__CertificateCheck__WarnDays` (Standard 14) Tagen abläuft (täglich geprüft – Let's Encrypt verschickt selbst keine Erinnerungen mehr; der Server prüft seine öffentliche Adresse aus dem Container heraus und schreibt, wo sie dort nicht erreichbar ist, nur eine Zeile ins Log), eine beschädigte Datenbank (einmal am Tag durchgelesen), eine Uhr des Servers, die um mehr als eine Minute falsch geht (einmal am Tag mit der Uhrzeit in der Antwort der Versionsprüfung verglichen), ein Datum des Servers, das vorgesprungen ist (siehe `Mkits__History__RetentionDays` in Abschnitt 10) und eine neuere Server-Version (täglich geprüft, einmal je Version – nach Ablauf der Verlaufs-Aufbewahrung als Erinnerung erneut, falls der Server noch die ältere Version hat; abschalten mit `Mkits__Updates__CheckForServerUpdates=false`). E-Mails zu IP-Sperren sind auf `Mkits__Smtp__MaxNotificationsPerHour` (Standard 20) pro Stunde begrenzt, damit ein Angriff Ihr Postfach nicht flutet; die übrigen Benachrichtigungen sind von sich aus selten und werden immer versendet – ein Angriff, der viele Adressen sperren lässt, kann sie nicht unterdrücken. Lehnt der Mailserver eine E-Mail ab, wird sie noch zweimal versucht (nach 30 Sekunden und 2 Minuten); ein Fehler bei einem Admin betrifft die anderen nicht.

## 9. Audit-Log und Aufzeichnungen

- *Audit-Log* (obere Navigation): Filter nach Ereignistyp und Freitext (Benutzer-, Geräte- oder Gruppenname, IP, IDs, Details), neueste zuerst, 50 je Seite. Das Log ist per Hash-Kette verkettet; *Integrität prüfen* erkennt veränderte oder gelöschte Einträge. Der Server prüft das außerdem einmal täglich selbst: Wurde ein Eintrag verändert oder entfernt, protokolliert er einen Fehler, schreibt den Admins eine E-Mail und löscht 30 Tage lang keine alten Audit-Einträge, damit Sie sie als Beweis exportieren können; danach läuft die Aufbewahrung weiter. *Als CSV exportieren* lädt alle Einträge herunter, die den aktuellen Filtern entsprechen (älteste zuerst, UTF-8; Spalten `id, timestamp_utc, event_type, actor_type, actor_id, actor_name, ip, target_type, target_id, details, previous_hash, hash`), z. B. zur Archivierung oder für ein SIEM. Werte, die eine Tabellenkalkulation als Formel ausführen würde, beginnen mit `'`. Jeder Export wird selbst protokolliert (`audit.exported`).
- *Aufzeichnungen* (Admin → Aufzeichnungen): aufgezeichnete Sitzungen abspielen oder löschen. Der Player zeigt die Standbilder des Kundenbildschirms im zeitlichen Verlauf neben Chat, Dateiübertragungen und Ereignissen; Tastatureingaben und Terminal-Inhalte werden nicht aufgezeichnet. Die Liste nennt den Kunden (Ihre Notiz, sonst den Computer) und den Supporter. Das Öffnen (`recording.viewed`) und Löschen (`recording.deleted`) einer Aufzeichnung wird protokolliert; eine Sitzung, die noch aufgezeichnet wird, muss erst enden, bevor sich ihre Aufzeichnung löschen lässt. *Unvollständig* heißt, dass das Ende fehlt (Größenlimit, wenig Speicherplatz, ein Speicherfehler oder ein unerwarteter Stopp des Servers). Aufzeichnungen werden nach Ablauf der Aufbewahrungsfrist automatisch gelöscht. Kann der Server eine Aufzeichnung nicht speichern (Datenträger voll, Ordner nicht beschreibbar), endet die Aufzeichnung an dieser Stelle (hatte sie schon begonnen, wird sie als gekürzt markiert, sonst entsteht keine); die Sitzung selbst läuft weiter und der Server protokolliert einen Fehler. Damit es nicht so weit kommt, überwacht der Server den freien Speicher des Daten-Volumes (alle 15 Minuten): Unterhalb von `Mkits__Storage__MinFreeMegabytes` (Standard 2048 MB) enden laufende Aufzeichnungen endgültig (als gekürzt markiert, im Audit-Log als `recording.truncated` mit Grund `disk_space`), neue enden direkt nach dem Start, die Admins erhalten eine E-Mail (höchstens einmal am Tag) und `/health` meldet `Degraded`. Der restliche Platz bleibt der Datenbank vorbehalten – Anmeldungen, Audit-Log und Sitzungen funktionieren weiter. Schaffen Sie Platz, indem Sie Aufzeichnungen löschen, `Mkits__Recording__RetentionDays` verkürzen oder das Volume vergrößern; danach werden neue Sitzungen wieder aufgezeichnet. Welche Sitzungen aufgezeichnet werden: siehe `Mkits__Recording__*` unten.

## 10. Einstellungsreferenz

Umgebungsvariablen (`Abschnitt__Schlüssel`) haben Vorrang vor Einstellungen aus der Admin-Oberfläche. ✅ = heute verfügbar, 🔜 = geplant (Name kann sich bis zur Freigabe der Funktion noch ändern).

| Einstellung | Standard | | Beschreibung |
|---|---|---|---|
| `Mkits__PublicBaseUrl` | – | ✅ | öffentliche URL des Servers |
| `Mkits__DataDirectory` | `/data` | ✅ | Datenverzeichnis |
| `Mkits__ReverseProxy__KnownProxies__N` | – | ✅ | vertrauenswürdige Proxy-IPs |
| `Mkits__ReverseProxy__KnownNetworks__N` | – | ✅ | vertrauenswürdige Proxy-Netze (CIDR) |
| `Mkits__ReverseProxy__ForwardLimit` | `1` | ✅ | Proxy-Stufen |
| `Mkits__IpBan__MaxFailures` | `5` | ✅ | Fehlversuche bis zur Sperre |
| `Mkits__IpBan__Window` | `00:10:00` | ✅ | Zählzeitraum |
| `Mkits__IpBan__BanDuration` | `7.00:00:00` | ✅ | Sperrdauer (t.hh:mm:ss) |
| `Mkits__IpBan__IPv6PrefixLength` | `64` | ✅ | IPv6-Zusammenfassung |
| `Mkits__IpBan__AllowList__N` / `DenyList__N` | – | ✅ | CIDR-Listen (zusätzlich zur Admin-Oberfläche) |
| `Mkits__RateLimits__Enabled` | `true` | ✅ | Rate-Limits in der Anwendung pro Client (zusätzlich zu nginx); Loopback und die IP-Allow-List sind ausgenommen |
| `Mkits__RateLimits__AuthPerMinute` | `20` | ✅ | Anmelde-, 2FA-, Setup- und Sitzungscode-Absendungen pro Client und Minute (danach HTTP 429) |
| `Mkits__RateLimits__ConnectionsPerMinute` | `300` | ✅ | WebSocket-Verbindungsversuche von Agents/Viewern pro Client und Minute – erhöhen, wenn viele installierte Agents eine NAT-Adresse teilen |
| `Mkits__Metrics__Enabled` | `false` | ✅ | Prometheus-Endpunkt `/metrics` (siehe § 12) |
| `Mkits__Metrics__AllowedNetworks__N` | – | ✅ | Netze, die ohne Token abfragen dürfen (Loopback immer), z. B. das Docker-Netz von Prometheus `172.18.0.0/16` |
| `Mkits__Metrics__Token` | – | ✅ | Bearer-Token (≥ 32 Zeichen) für Abfragen von außerhalb dieser Netze |
| `Mkits__Sessions__CodeLength` | `8` | ✅ | Stellen des Adhoc-Codes (6–12) |
| `Mkits__Sessions__CodeLifetime` | `00:10:00` | ✅ | Gültigkeit unbenutzter Codes |
| `Mkits__Sessions__MaxActiveCodes` | `50` | ✅ | serverweite Grenze offener Codes (bei 8 Stellen höchstens 1000) |
| `Mkits__Sessions__MaxActiveCodesPerUser` | `10` | ✅ | offene Codes je Supporter |
| `Mkits__Sessions__ConsentTimeout` | `00:02:00` | ✅ | Zeit für die Zustimmung am Gerät |
| `Mkits__Sessions__SuspendGracePeriod` | `00:03:00` | ✅ | wie lange eine Sitzung nach einem Verbindungsabbruch auf den Computer des Kunden wartet, und wie lange (höchstens 5 Minuten) ein Supporter zurückkommt, ohne dass der Kunde erneut gefragt wird |
| `Mkits__Sessions__MaxDuration` | `08:00:00` | ✅ | maximale Sitzungsdauer |
| `Mkits__Security__RequireTwoFactorForUsers` | `false` | ✅ | 2FA auch für User: ohne sie werden sie nach der Anmeldung zur Einrichtung geleitet und können keine Sitzung, Geräteliste und keinen Viewer öffnen |
| `Mkits__Smtp__Host`, `__Port` (587), `__Security` (StartTls), `__UserName`, `__Password`, `__From` | – | ✅ | E-Mail (Abschnitt 8); leerer Host = deaktiviert |
| `Mkits__Smtp__MaxNotificationsPerHour` | `20` | ✅ | Schutz vor Mail-Fluten: E-Mails zu IP-Sperren je Stunde (alle Empfänger zusammen) |
| `Mkits__Updates__CheckForServerUpdates` | `true` | ✅ | fragt einmal täglich den GitHub-Release-Feed ab (ausgehendes https zu `api.github.com`) und schreibt den Admins bei einer neueren Version; `false`, wo der Server nicht ins Internet darf |
| `Mkits__Updates__ReleasesUrl` | GitHub-API, neueste Version von MK-ITS/MKITS-SupportSuite | ✅ | Release-Feed (https) – für einen Fork |
| `Mkits__Recording__AdHoc` | `Off` | ✅ | Ad-hoc-Sitzungen: `Off`, `Optional` (der Supporter wählt beim Erstellen des Codes *Sitzung aufzeichnen*) oder `Required` (jede Sitzung; ADR-0031). Installierte Geräte folgen der Einstellung *Aufzeichnung* ihrer Gruppe |
| `Mkits__Recording__RetentionDays` | `30` | ✅ | Aufzeichnungen werden nach so vielen Tagen gelöscht |
| `Mkits__History__RetentionDays` | `90` | ✅ | Audit-Einträge, beendete Sitzungen und abgelaufene oder aufgehobene IP-Sperren werden nach so vielen Tagen gelöscht (`0` = unbegrenzt aufbewahren; die Löschung selbst bleibt im Audit-Log, die Integritätsprüfung besteht weiter – ADR-0035). Wer länger aufbewahren muss, exportiert das Audit-Log vorher. Springt das Datum des Servers vor (um mehr als einen Tag im laufenden Betrieb oder beim Start um mehr als 7 Tage seit dem letzten Audit-Eintrag), wird einen Tag lang nichts gelöscht – auch keine Aufzeichnungen –, und die Admins bekommen eine E-Mail: Ein falsches Datum würde sonst alles löschen |
| `Mkits__Recording__MaxBytesPerSession` | `2147483648` | ✅ | Größenlimit einer Aufzeichnung; der Rest wird verworfen (im Audit-Log als `recording.truncated`) |
| `Mkits__CertificateCheck__WarnDays` | `14` | ✅ | so viele Tage vor dem Ablauf des TLS-Zertifikats der öffentlichen Adresse werden die Admins gewarnt (Abschnitt 8); `0` = aus |
| `Mkits__Storage__MinFreeMegabytes` | `2048` | ✅ | freier Speicher, der auf dem Daten-Volume frei bleibt: darunter enden Aufzeichnungen und die Admins werden gewarnt (Abschnitt 9); `0` = aus |
| `Mkits__Branding__OrganizationName` | – | ✅ | Name Ihrer Organisation in der Kopfzeile, im Seitentitel und im Portal („Fernwartung durch …“); ADR-0034 |
| `Mkits__Branding__LogoFile` | – | ✅ | Logo in der Kopfzeile: Dateiname eines PNG-, JPEG- oder WebP-Bilds (≤ 512 KB) in `<data>/branding/`, z. B. `logo.png` (kein SVG) |
| `Mkits__Branding__AccentColor` | – | ✅ | Farbe von Schaltflächen und Links, `#RRGGBB` (im dunklen Design eine hellere Variante) |
| `Mkits__Branding__PortalText` | – | ✅ | Text für Kunden im Portal, z. B. wie sie Ihr Team erreichen (reiner Text, ≤ 1.000 Zeichen) |

## 11. Gespeicherte Daten (Datenschutz)

| Daten | Zweck | Aufbewahrung |
|---|---|---|
| Benutzerkonten (Name, E-Mail, Passwort-Hash, 2FA-Geheimnis) | Anmeldung | bis zur Löschung |
| Geräte (Name, Betriebssystem, Agent-Version, letzte IP, zuletzt gesehen) | dauerhafter Zugriff | bis zur Entfernung |
| Sitzungsmetadaten (wer, wann, welches Gerät, Dauer, IPs, Zustimmungsergebnis) | Betrieb, Nachvollziehbarkeit | 90 Tage nach dem Ende (`Mkits__History__RetentionDays`); so lange wie ihre Aufzeichnung |
| Audit-Log | Nachvollziehbarkeit | 90 Tage (`Mkits__History__RetentionDays`; 30 Tage länger, wenn die tägliche Integritätsprüfung einen Schaden findet) |
| Fehlversuche | Schutz vor Brute-Force-Angriffen | nur im Arbeitsspeicher, für das Zählfenster (Standard 10 Minuten) |
| IP-Sperren | Schutz vor Brute-Force-Angriffen | solange aktiv, danach 90 Tage (`Mkits__History__RetentionDays`) |
| Aufzeichnungen (nur wenn aktiviert und allen Beteiligten angekündigt) | Dokumentation | 30 Tage (einstellbar) |

Sitzungsinhalte (Bildschirm, Tastatureingaben, Dateien, Chat, Shell) nicht aufgezeichneter Sitzungen sind Ende-zu-Ende-verschlüsselt und werden auf dem Server **nicht** gespeichert. Die tägliche Update-Prüfung (`Mkits__Updates__CheckForServerUpdates`) sendet nur die Server-Version an GitHub (und damit seine IP-Adresse) – keine Benutzer-, Geräte- oder Sitzungsdaten. Die tägliche Zertifikatsprüfung verbindet sich nur mit der eigenen öffentlichen Adresse des Servers. Sie sind Verantwortlicher im Sinne der DSGVO; informieren Sie Ihre Benutzer und Kunden entsprechend.

## 12. Überwachung und Logs

- Health: `https://support.example.com/health` (`Healthy` / `Degraded` / `Unhealthy`) – geeignet für Uptime-Monitoring. `Degraded` (weiterhin HTTP 200) bedeutet, dass auf dem Daten-Volume wenig Platz frei ist und Aufzeichnungen angehalten sind; `Unhealthy` (HTTP 503), dass das Datenverzeichnis nicht beschreibbar ist.
- Version: `https://support.example.com/api/system/version`.
- Logs: `sudo docker compose -f /opt/mkits/docker-compose.yml logs -f server` (von Docker rotiert: 5 × 20 MB).
- Logs enthalten niemals Passwörter, Sitzungscodes, Tokens oder Schlüssel.
- Metriken (Prometheus): Mit `Mkits__Metrics__Enabled=true` liefert `GET /metrics` laufende Sitzungen
  (`mkits_sessions_live`), verbundene installierte Agents (`mkits_devices_online`), offene Relay-Verbindungen nach
  Rolle, Relay-Datenvolumen (`mkits_relay_bytes_total` nach Richtung und Rolle), verworfene Videobilder, Fehlversuche
  nach Art (`mkits_auth_failures_total`), automatische IP-Sperren und die .NET-Laufzeit (`dotnet_*`). Nur Zahlen –
  keine Sitzungs-IDs, Codes, Namen oder Adressen. Prometheus im selben Docker-Netz fragt den Container direkt ab
  (`server:8080`; dieses Netz in `Mkits__Metrics__AllowedNetworks__0` eintragen); über nginx antwortet `/metrics` mit 404.
- Installierte Agents: `agent.log` (rotierend) unter Windows, `journalctl -u mkits-agent` unter Linux.
