# Installationsanleitung

> 🇬🇧 English version: [../en/installation.md](../en/installation.md)

Diese Anleitung installiert den **Server** der MKITS-SupportSuite auf Ubuntu Server mit Docker, hinter nginx mit einem Let's-Encrypt-Zertifikat.
Die Agents auf den Endgeräten werden später installiert (siehe [Administrationshandbuch](administration.md), Abschnitt 5).

> **Projektstand:** Für Windows und Linux funktionsfähig vor der ersten Version (0.x); den Funktionsstand zeigt das [Administrationshandbuch](administration.md). Abschnitte mit geplantem Verhalten sind mit *(geplant)* markiert.

## 1. Voraussetzungen

| Punkt | Minimum | Empfohlen |
|---|---|---|
| Betriebssystem | Ubuntu Server 26.04 LTS (64 Bit) | ebenso |
| CPU / RAM | 2 vCPU / 2 GB | 4 vCPU / 4 GB |
| Festplatte | 20 GB | 50 GB + Platz für Aufzeichnungen |
| Netzwerk | öffentliche IPv4 (und/oder IPv6), TCP **80** und **443** erreichbar | 100 Mbit/s symmetrisch (≈ 1–5 Mbit/s je aktiver Sitzung) |
| DNS | ein Hostname, der auf den Server zeigt, z. B. `support.example.com` – legen Sie den endgültigen Namen fest, bevor Sie Agents verteilen (sie behalten ihn; Administrationshandbuch § 5.3) | |

Es werden nur Port 80 (Zertifikatsprüfung und Umleitung) und 443 benötigt. Agents und Supporter verbinden sich ausschließlich per HTTPS/WSS über 443.

## 2. Server vorbereiten

```bash
sudo apt update && sudo apt full-upgrade -y
sudo timedatectl set-timezone Europe/Berlin      # optional, nur für Logs

# Firewall: SSH, HTTP, HTTPS
sudo apt install -y ufw
sudo ufw allow OpenSSH
sudo ufw allow 80/tcp
sudo ufw allow 443/tcp
sudo ufw enable
```

## 3. Docker installieren

Die Ubuntu-eigenen Pakete genügen:

```bash
sudo apt install -y docker.io docker-compose-v2
sudo systemctl enable --now docker
docker compose version      # muss eine Version ausgeben
```

(Alternativ das offizielle Docker-Repository verwenden – siehe docs.docker.com.)

## 4. Server-Container bereitstellen

```bash
sudo mkdir -p /opt/mkits && cd /opt/mkits
sudo curl -fsSLO https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/docker-compose.yml
sudo curl -fsSL -o .env https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/env.example
sudo chmod 600 .env
sudo nano .env
```

Diese Dateien gehören zum neuesten Release und starten dessen Image (`MKITS_IMAGE=…:0.1` erhält die Fehlerbehebungen von 0.1). Dateien aus dem Branch `main` starten `edge`, den Entwicklungsstand – nur zum Testen. Eine Vorabversion (`-rc`) hat ihre Dateien auf ihrer eigenen Seite unter *Releases*.

Mindestens setzen:

```ini
MKITS_PUBLIC_BASE_URL=https://support.example.com
```

Starten:

```bash
sudo docker compose pull
sudo docker compose up -d
sudo docker compose ps                     # STATUS muss "running" sein
curl -fsS http://127.0.0.1:8080/health     # → Healthy
```

Der Container:

- lauscht nur auf `127.0.0.1:8080` (ohne nginx von außen nicht erreichbar),
- läuft als Nicht-Root-Benutzer mit schreibgeschütztem Dateisystem und ohne Linux-Capabilities,
- speichert alle dauerhaften Daten im Docker-Volume `mkits_mkits-data` (eingehängt unter `/data`).

> **Aus dem Quellcode bauen** statt das Image zu laden: Repository klonen, in `deploy/docker/docker-compose.yml` die Zeile `image:` durch den auskommentierten `build:`-Abschnitt ersetzen und `docker compose up -d --build` ausführen.

## 5. nginx und TLS-Zertifikat einrichten

```bash
sudo apt install -y nginx certbot

# 1) Zertifikat über die nginx-Standardseite beziehen (liefert /var/www/html auf Port 80 aus)
sudo certbot certonly --webroot -w /var/www/html -d support.example.com \
     --agree-tos -m admin@example.com --no-eff-email \
     --deploy-hook "systemctl reload nginx"

# 2) MKITS-Konfiguration installieren
sudo curl -fsSL -o /etc/nginx/sites-available/mkits.conf \
     https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/mkits.conf
sudo sed -i 's/support.example.com/IHR.HOST.NAME/g' /etc/nginx/sites-available/mkits.conf
sudo ln -s /etc/nginx/sites-available/mkits.conf /etc/nginx/sites-enabled/mkits.conf
sudo rm /etc/nginx/sites-enabled/default

# 3) Platz für viele Verbindungen: Jeder Agent und jeder Viewer hält einen WebSocket, der zwei nginx-Verbindungen belegt
#    (Client- und Serverseite). Ubuntus Vorgabe (768 je Worker, 1024 offene Dateien) reicht nicht für einige hundert Geräte.
sudo sed -i -E 's/^([[:space:]]*)worker_connections[[:space:]]+[0-9]+;/\1worker_connections 8192;/' /etc/nginx/nginx.conf
if grep -qE '^[[:space:]]*worker_rlimit_nofile[[:space:]]' /etc/nginx/nginx.conf; then
  sudo sed -i -E 's/^([[:space:]]*)worker_rlimit_nofile[[:space:]]+[0-9]+;/\1worker_rlimit_nofile 16384;/' /etc/nginx/nginx.conf
else
  sudo sed -i '1i worker_rlimit_nofile 16384;' /etc/nginx/nginx.conf
fi

# 4) Prüfen und aktivieren
sudo nginx -t && sudo systemctl reload nginx
```

Zertifikate werden automatisch erneuert (`certbot.timer`); nginx wird über den Deploy-Hook neu geladen.

Was die nginx-Konfiguration leistet:

- leitet HTTP auf HTTPS um, nur TLS 1.2/1.3, HSTS,
- leitet WebSockets (`/ws/`) mit langen Timeouts und ohne Pufferung weiter,
- setzt `X-Forwarded-For` auf die echte Client-Adresse (vom Client mitgeschickte Werte werden verworfen),
- begrenzt die Anfragerate für Anmeldung und Sitzungscodes (der Server sperrt auffällige IPs zusätzlich).

## 6. Prüfen

```bash
curl -fsS https://support.example.com/health
curl -fsS https://support.example.com/api/system/version
```

Erwartet: `Healthy` und ein JSON-Dokument mit Produkt, Version und Lizenz.

## 7. Erster Administrator

Beim ersten Start ohne Administrator schreibt der Server ein einmaliges **Setup-Token** ins Log:

```bash
sudo docker compose -f /opt/mkits/docker-compose.yml logs server | grep -i "setup token"
```

Erscheinen mehrere Zeilen (der Server wurde zwischendurch neu gestartet), gilt nur das neueste Token. `https://support.example.com/setup` öffnen, Token eingeben und das erste Admin-Konto anlegen (Zwei-Faktor-Anmeldung ist für Admins Pflicht). Danach ist das Token ungültig.

**Ihr eigenes Büro:** Arbeiten Ihre Supporter aus einem Netz mit fester öffentlicher Adresse, tragen Sie diese gleich in die Allow-Liste ein – *IP-Sperren* → Allow-Liste, oder `Mkits__IpBan__AllowList__0=203.0.113.17/32` in der `.env`. IP-Sperren zählen je Adresse, und Ihr ganzes Team teilt sich diese eine: Fünf vertippte Passwörter oder Authenticator-Codes innerhalb von zehn Minuten würden das Büro für sieben Tage sperren, mit allen Supportern und Admins darin. Adressen auf der Allow-Liste werden nie gesperrt und sind von den Ratenbegrenzungen der Anwendung ausgenommen (Fehlanmeldungen sperren weiterhin nach zehn Versuchen das Konto). Ist es doch passiert: Melden Sie sich aus einem anderen Netz an (z. B. über den Hotspot eines Handys) und heben Sie die Sperre unter *IP-Sperren* auf, oder tragen Sie die Adresse in `Mkits__IpBan__AllowList__0` ein und führen Sie `sudo docker compose up -d` aus. Tragen Sie nur Netze ein, die Sie selbst kontrollieren.

## 8. Konfiguration

Der Server wird über Umgebungsvariablen in `/opt/mkits/.env` bzw. `docker-compose.yml` konfiguriert (Format `Abschnitt__Schlüssel`, Listeneinträge `Schlüssel__0`, `Schlüssel__1`, …). Nach Änderungen: `sudo docker compose up -d`.
Ungültige Werte stoppen den Server beim Start mit einer klaren Meldung in `docker compose logs server`.

| Variable | Standard | Beschreibung |
|---|---|---|
| `Mkits__PublicBaseUrl` | – (in Docker Pflicht) | Öffentliche URL, z. B. `https://support.example.com` |
| `Mkits__DataDirectory` | `/data` | Datenverzeichnis im Container |
| `Mkits__ReverseProxy__KnownProxies__0…n` | – | zusätzliche vertrauenswürdige Proxy-IPs |
| `Mkits__ReverseProxy__KnownNetworks__0…n` | `172.30.80.0/24` (Compose) | vertrauenswürdige Proxy-Netze (CIDR) |
| `Mkits__ReverseProxy__ForwardLimit` | `1` | Anzahl Proxy-Stufen |

Weitere Einstellungen (IP-Sperren, Sitzungen, SMTP, Aufbewahrung) stehen im [Administrationshandbuch](administration.md#10-einstellungsreferenz).

> ⚠️ Nur die eigenen, echten Proxys als vertrauenswürdig eintragen. Sonst könnten Clients ihre IP-Adresse fälschen und IP-Sperren umgehen.

### 8.1 Support-Clients für das Kundenportal

**Der Windows-Client und der Linux-Client (AppImage, x86_64 und arm64) sind im Server-Image enthalten** (gleiche Version wie der Server): Das Kundenportal bietet sie für Adhoc-Sitzungen an, und Admins laden den Windows-Client als `MKITS-Agent.exe` und die Linux-Agent-Pakete `mkits-agent_amd64.deb` / `mkits-agent_arm64.deb` für dauerhafte Geräte herunter (*Geräteverwaltung* → Registrierungstoken erstellen → Links beim Token). Es muss nichts kopiert werden.

Dateien im Datenvolume haben Vorrang vor den mitgelieferten – z. B. ein code-signierter Build (ADR-0009) oder Clients für weitere Plattformen:

```bash
# Ordner einmalig anlegen
docker compose exec server mkdir -p /data/agents/windows-x64 /data/agents/linux-x64 /data/agents/linux-arm64 /data/agents/android
# Optional: eigener (z. B. signierter) Windows-Build statt des mitgelieferten
docker compose cp MKITS-Support.exe server:/data/agents/windows-x64/MKITS-Support.exe
# Linux-Clients (AppImage); Android (APK), sobald verfügbar
docker compose cp MKITS-Support-x86_64.AppImage server:/data/agents/linux-x64/MKITS-Support.AppImage
docker compose cp MKITS-Support-aarch64.AppImage server:/data/agents/linux-arm64/MKITS-Support.AppImage
docker compose cp MKITS-Support.apk server:/data/agents/android/MKITS-Support.apk
```

Entfernen Sie eine kopierte Datei wieder, um zur mitgelieferten Version zurückzukehren (sonst bliebe nach Server-Updates eine alte Kopie in Gebrauch). *Administration → Einstellungen → Support-Clients* zeigt, welche Dateien gefunden wurden. Kunden laden die Datei unter einem Namen herunter, der Ihre Serveradresse und den Sitzungscode enthält (`MKITS-Support_support.example.com_12345678.exe`), sodass der Client ohne weitere Eingabe verbindet. Die Dateien werden bei jedem Download neu gelesen – ein Austausch erfordert keinen Neustart.

> Der mitgelieferte Client ist noch nicht code-signiert: Windows SmartScreen kann beim ersten Start warnen (*Weitere Informationen → Trotzdem ausführen*).

## 9. Updates

Der Server prüft einmal täglich, ob es eine neuere Version gibt, und schreibt den Admins eine E-Mail (Abschnitt 8 des Administrationshandbuchs; `Mkits__Updates__CheckForServerUpdates=false` schaltet das ab, z. B. ohne Internetzugang).

```bash
cd /opt/mkits
# vorher sichern (Abschnitt 10)
sudo docker compose pull
sudo docker compose up -d
sudo docker image prune -f
```

Datenbank-Migrationen laufen beim Start automatisch. Den Image-Tag wählen Sie in `.env` (`MKITS_IMAGE=ghcr.io/mk-its/mkits-supportsuite-server:<Tag>`): Eine Version wie `0.1.0` bleibt fest, `0.1` erhält die Fehlerbehebungen von 0.1, `latest` folgt jedem Release und `edge` dem Entwicklungsstand von `main`. Lesen Sie vor einem Update auf eine neue Minor- oder Major-Version die Release-Hinweise auf der [Release-Seite](https://github.com/MK-ITS/MKITS-SupportSuite/releases) des Projekts (auch in `CHANGELOG.md`). Die im Image enthaltenen Clients werden mit aktualisiert; installierte Agents aktualisieren sich selbst (signierte Updates).

## 10. Sicherung und Wiederherstellung

Der gesamte Zustand liegt im Volume `mkits_mkits-data` (Datenbank, Schlüssel, Aufzeichnungen, Agent-Pakete). **Die Schlüssel werden zwingend benötigt** – ohne sie gehen Anmeldungen, Zwei-Faktor-Anmeldung (Authenticator und Wiederherstellungscodes), Gerätevertrauen und Aufzeichnungen verloren.

Sicherung (kurze Unterbrechung, konsistent) mit dem Skript aus dem Repository. Es hält den Server nur für die Kopie an und startet ihn in jedem Fall wieder, behält die neuesten 7 Archive (`KEEP`) und läuft nicht, wenn der Sicherungsordner weniger freien Platz hat, als das Volume enthält, oder wenn das Volume fehlt bzw. keine Datenbank enthält:

```bash
cd /opt/mkits
sudo curl -fsSLO https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/mkits-backup.sh
sudo curl -fsSLO https://github.com/MK-ITS/MKITS-SupportSuite/releases/latest/download/mkits-restore.sh
sudo chmod 700 mkits-backup.sh mkits-restore.sh
sudo ./mkits-backup.sh /var/backups/mkits        # Probelauf
# täglich um 03:17:
echo '17 3 * * * root /opt/mkits/mkits-backup.sh /var/backups/mkits >> /var/log/mkits-backup.log 2>&1' | sudo tee /etc/cron.d/mkits-backup
```

Jedes Archiv ist so groß wie das Volume (Aufzeichnungen lassen sich kaum komprimieren); 7 Archive brauchen also etwa das 7-Fache. Legen Sie den Sicherungsordner auf **eine andere Platte** oder kopieren Sie die Archive vom Server weg: Auf derselben Platte belegen sie den Platz, den der Server braucht, und unterhalb von `Mkits__Storage__MinFreeMegabytes` hält der Server Aufzeichnungen an (Administrationshandbuch § 9). Eine Sicherung auf der Platte des Servers übersteht zudem deren Ausfall nicht.

Neben jedem Archiv sichert das Skript Ihre Einstellungen (`.env` und `docker-compose.yml`) als `mkits-config-….tar.gz`; sie liegen nicht im Volume.

**Wiederherstellung** – in dieselbe oder eine neuere Server-Version (Datenbankmigrationen laufen nur vorwärts; ein älterer Server lehnt eine neuere Datenbank ab und nennt das in seinem Log):

```bash
cd /opt/mkits
sudo ./mkits-restore.sh /var/backups/mkits/mkits-data-JJJJ-MM-TT_HHMMSS.tar.gz
```

Das Skript liest das ganze Archiv, bevor es etwas ändert, fragt nach (Antwort: `restore`), sichert die aktuellen Daten als `mkits-before-restore-….tar.gz` im selben Ordner (`SAFETY_COPY=no` überspringt das, z. B. wenn sie nicht mehr lesbar sind), ersetzt die Daten und startet den Server. Scheitert es mittendrin, bleibt der Server angehalten, und das Skript sagt, was zu tun ist. Löschen Sie das Archiv `mkits-before-restore`, sobald alles läuft – es enthält personenbezogene Daten.

Auf einem **neuen Rechner** richten Sie zuerst Docker und nginx ein (Abschnitte 2, 3 und 5), entpacken dann Ihre Einstellungen, statt neue anzulegen, und stellen wieder her. Der DNS-Name muss auf den neuen Rechner zeigen; die Agents verbinden sich von selbst:

```bash
sudo mkdir -p /opt/mkits && cd /opt/mkits
sudo tar xzf /pfad/zu/mkits-config-JJJJ-MM-TT_HHMMSS.tar.gz
# mkits-restore.sh wie oben herunterladen, dann:
sudo ./mkits-restore.sh /pfad/zu/mkits-data-JJJJ-MM-TT_HHMMSS.tar.gz
```

**Nach einer Wiederherstellung** ist alles seit der Sicherung rückgängig gemacht:

- **Seitdem entzogene Zugänge gelten wieder.** Prüfen Sie *Benutzer* (entfernte oder gesperrte Konten, Rollen, geänderte Passwörter), die Berechtigungen der Gerätegruppen und die Registrierungs-Token.
- **Seitdem registrierte Geräte fehlen**, ihre Agents werden abgewiesen. Sie versuchen es alle fünf Minuten; *Geräte* zeigt sie unter *Unbekannte Computer*. Führen Sie dort den Installationsbefehl mit `--reenroll` und einem neuen Token erneut aus.
- Seitdem entfernte Geräte stehen wieder in der Liste; ihre Agents gibt es meist nicht mehr. Entfernen Sie sie erneut.
- Aufzeichnungen, Sitzungen und Audit-Einträge seit der Sicherung sind verloren. Ist die Sicherung älter als eine Woche, hält der Server das für einen Sprung seiner Uhr: Er löscht einen Tag lang nichts und verschickt eine E-Mail (Administrationshandbuch § 10, `Mkits__History__RetentionDays`).

Der Server liest seine Datenbank einmal am Tag durch und benachrichtigt die Admins per E-Mail, wenn sie beschädigt ist. Halten Sie dann sofort die tägliche Sicherung an, sonst ersetzt sie das letzte gute Archiv, und spielen Sie das neueste aus der Zeit vor dem Schaden ein.

Sicherungen verschlüsselt und außer Haus aufbewahren – sie enthalten Schlüsselmaterial und mit den Einstellungen auch das Passwort Ihres Mailservers.

## 11. Deinstallation

```bash
cd /opt/mkits
sudo docker compose down --volumes      # --volumes löscht ALLE Daten unwiderruflich
sudo rm -rf /opt/mkits /etc/nginx/sites-enabled/mkits.conf /etc/nginx/sites-available/mkits.conf
sudo systemctl reload nginx
```

## 12. Fehlerbehebung

| Symptom | Ursache / Lösung |
|---|---|
| `502 Bad Gateway` | Container läuft nicht: `sudo docker compose ps`, `sudo docker compose logs server` |
| Container startet ständig neu | Konfigurationsfehler – das Log nennt die ungültige Einstellung (`OptionsValidationException`) |
| … und das Log meldet *The database was used by a newer server* | das Image ist älter als die Datenbank, z. B. nach der Rückkehr zu einer früheren Version: das neuere Image wieder starten oder die Sicherung von vor dem Update einspielen (Abschnitt 10) |
| `/health` meldet `Unhealthy` | Datenvolume nicht beschreibbar – Volume und Besitzer (`1654`) prüfen |
| der einzige Admin ist ausgesperrt (Passwort oder Authenticator verloren) | `sudo docker compose exec server dotnet MKITS.SupportSuite.Server.dll recover-admin <Benutzername>` (Administrationshandbuch § 4) |
| `/health` meldet `Degraded` | Datenvolume fast voll, Aufzeichnungen angehalten – Platz schaffen (`sudo docker system df -v`, alte Aufzeichnungen löschen) oder das Volume vergrößern (Administrationshandbuch § 9) |
| Agents/Viewer verbinden sich nicht (WebSocket-Fehler) | `/ws/`-Block in nginx fehlt oder wurde verändert (Upgrade-/Connection-Header) |
| Einige Geräte bleiben offline, das Fehlerprotokoll von nginx (`/var/log/nginx/error.log`) meldet `worker_connections are not enough` oder `Too many open files` | das Verbindungslimit aus Abschnitt 5, Schritt 3 fehlt: `worker_connections` und `worker_rlimit_nofile` in `/etc/nginx/nginx.conf` setzen, dann `sudo nginx -t && sudo systemctl reload nginx` |
| Mehrere Supporter in einem Büro erhalten beim Anmelden oder Öffnen von Sitzungen *429 Too Many Requests* (oder *503*) | nginx begrenzt Anfragen und Verbindungen je Adresse, und das Büro teilt sich eine: Die Grenzen in `mkits.conf` sind für ein Team ausgelegt (20 Anmelde-Übermittlungen pro Minute, 100 gleichzeitige Anfragen, 500 WebSockets je Adresse). Eine ältere `mkits.conf` hatte 10 pro Minute (die Anmeldeseite selbst mitgezählt) und 50 Verbindungen – ersetzen Sie sie durch die aktuelle aus dem Release oder erhöhen Sie die Werte. |
| Alle Anfragen scheinen von `172.30.80.1` zu kommen | Proxy-Vertrauen fehlt – `Mkits__ReverseProxy__KnownNetworks__0` aus der Compose-Datei beibehalten (das Server-Log warnt: „X-Forwarded-For from … which is not a trusted proxy“). Fehlversuche, die noch die Adresse eines vertrauenswürdigen Proxys tragen, zählen nie für IP-Sperren – ein Proxy ohne `X-Forwarded-For` kann also nicht gesperrt werden und alle aussperren |
| Zertifikatsfehler | `sudo certbot certificates`, `sudo certbot renew --dry-run` |
| Codes aus Authenticator-Apps werden bei allen abgelehnt, obwohl sie stimmen | die Uhr des Servers geht falsch; die Meldung auf der Anmeldeseite zeigt seine Uhrzeit. Auf dem Host prüfen: `timedatectl` sollte `System clock synchronized: yes` melden, sonst `sudo timedatectl set-ntp true`. Bis dahin mit einem Wiederherstellungscode anmelden |
