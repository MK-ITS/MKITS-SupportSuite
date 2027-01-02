# Test eines Release-Kandidaten

Checkliste, um einen Release-Kandidaten (`vX.Y.Z-rc.N`) auf echten Computern auszuprobieren, bevor er zum Release wird
(WORKPLAN 15.4). Die CI testet den Code bereits durchgängig, aber auf Linux-Runnern mit virtuellen Bildschirmen; diese
Liste deckt ab, was nur echte Rechner zeigen: Treiber, UAC- und Anmeldebildschirme, echte Wayland-Desktops, echte
Netzwerke.

Tragen Sie jedes Ergebnis in die Matrix am Ende ein. Ein fehlgeschlagener Punkt wird ein GitHub-Issue mit den
Schritten, der Version und – falls ein installierter Agent beteiligt war – dessen Protokoll (Windows:
`%ProgramData%\MKITS-SupportSuite\agent\agent.log`, Linux: `journalctl -u mkits-agent`), niemals mit Sitzungscodes oder
Passwörtern.

## 0. Vorbereitung

- Ein Testserver nach der [Installationsanleitung](installation.md), mit dem Image-Tag des Release-Kandidaten
  (`X.Y.Z-rc.N`), einer echten Domain und einem TLS-Zertifikat. Die heruntergeladenen Release-Dateien gegen
  `SHA256SUMS` prüfen ([releasing.md](../../releasing.md)).
- Zwei Konten: ein Admin und ein User, der als Supporter arbeitet.
- Testrechner aus der Matrix unten. Ein zweites Netz für die Kundenseite (z. B. ein Handy-Hotspot) zeigt Probleme mit
  echten Routern und Proxys.

## 1. Server und Weboberfläche

- [ ] Ersteinrichtung mit dem Setup-Token aus dem Container-Log; der Admin muss die Zwei-Faktor-Anmeldung einrichten.
- [ ] Fünf falsche Passwörter von einer Adresse → die Adresse wird gesperrt (*IP-Sperren*); die E-Mail kommt an, wenn
  SMTP eingerichtet ist; Entsperren funktioniert.
- [ ] Sprache (Deutsch/Englisch) unter *Mein Konto* umstellen.
- [ ] *Benutzer*: einen Benutzer bearbeiten, und sein Passwort zurücksetzen, während er in einer Sitzung ist: Sein Viewer
  (Browser und Desktop) schließt mit *Ihre Anmeldung ist beendet*, der Kunde sieht ihn gehen, und nach dem Anmelden kann er
  die Sitzung wieder öffnen. Einen Benutzer löschen: Das Audit-Log zeigt den Namen weiterhin.
- [ ] Ein falscher Code aus der Authenticator-App: Die Meldung zeigt die Uhrzeit des Servers, und sie stimmt.
- [ ] `mkits-backup.sh`, dann etwas ändern (Benutzer, Gerät), dann `mkits-restore.sh` mit diesem Archiv: Die Änderung ist
  rückgängig, Geräte verbinden sich wieder, Anmeldung und Wiedergabe einer Aufzeichnung funktionieren. Ein nach der
  Sicherung registriertes Gerät steht unter *Geräte* → *Unbekannte Computer*, und `--install … --reenroll` holt es zurück.
- [ ] *Audit-Log*: *Integrität prüfen* meldet kein Problem; *Als CSV exportieren* öffnet sich in einer Tabellenkalkulation.

## 2. Adhoc-Sitzung – Windows 10/11

- [ ] Der Supporter legt eine Sitzung an; auf dem Windows-Rechner nimmt das Portal den Code an und lädt
  `MKITS-Support_*.exe` herunter. SmartScreen warnt, weil der Client noch nicht signiert ist
  (*Weitere Informationen → Trotzdem ausführen*).
- [ ] Der Zustimmungsdialog nennt den Supporter und die Berechtigungen; *Ablehnen* verhindert die Verbindung,
  *Erlauben* verbindet.
- [ ] Der Sicherheitscode ist im Viewer und im Client-Fenster gleich.
- [ ] Bildschirm: Bild nach wenigen Sekunden, flüssige Bewegung, *Beste Qualität* ist scharf; Monitore wechseln; *1:1*.
- [ ] Maus, Mausrad und Tastatur, auch Umlaute und AltGr-Zeichen bei deutscher Tastatur; *Win*, *Alt+Tab*.
- [ ] Chat in beide Richtungen; je eine Datei in beide Richtungen (die Gegenseite muss annehmen); Zwischenablage in
  beide Richtungen.
- [ ] *Terminal* (PowerShell) mit den Rechten des angemeldeten Benutzers.
- [ ] *Mit Administratorrechten neu starten*: Windows fragt (UAC); danach sind UAC-Abfragen und Strg+Alt+Entf sichtbar
  und bedienbar, der Sperrbildschirm (Win+L) ist sichtbar und lässt sich entsperren, und das *Admin-Terminal* läuft als
  SYSTEM (`whoami`).
- [ ] Ohne Administratorrechte eine UAC-Abfrage öffnen oder den Computer sperren (Win+L): Nach einigen Sekunden meldet
  der Viewer, dass es kein Bild gibt; danach kommt das Bild von selbst wieder, auf demselben Monitor.
- [ ] Ohne Administratorrechte auf dem Kundencomputer den Task-Manager als Administrator starten und hineinklicken: Der
  Viewer meldet, dass Windows die Klicks ignoriert; ein Klick in ein anderes Fenster nimmt den Hinweis weg.
- [ ] Im Viewer *Strg* halten, auf dem Kundencomputer eine UAC-Abfrage öffnen, *Strg* loslassen und die Abfrage
  beantworten: Ein dort getippter Buchstabe ist danach ein Buchstabe, kein Tastenkürzel.
- [ ] *Zwischenablage tippen* in einen Texteditor, mit einem Text mit Umlauten und einem Passwort mit Sonderzeichen:
  Windows, Linux mit X11 und Linux mit Wayland.
- [ ] Auf dem Kundencomputer den Ruhezustand nach einer Minute einstellen und fünf Minuten nur zuschauen: Er bleibt an;
  zwei Minuten nachdem der Supporter gegangen ist, schläft er wie gewohnt ein. Ebenso auf einem installierten Gerät und
  unter Linux.
- [ ] Den Client in einer Remotedesktop-Sitzung starten und *Mit Administratorrechten neu starten* wählen: Der Supporter
  sieht weiterhin die Remotedesktop-Sitzung, nicht den Anmeldebildschirm der Konsole.
- [ ] Die Auflösung ändern sowie einen zweiten Monitor ab- und wieder anstecken, mit und ohne Administratorrechte: Bild
  und Monitorliste folgen innerhalb weniger Sekunden.
- [ ] Nach einer Sitzung mit Administratorrechten zeigt `sc query type= service state= all | findstr MKITSSupport-`
  nichts an; dann eine weitere solche Sitzung starten, den Computer aus dem *Admin-Terminal* neu starten
  (`shutdown /r /t 0`) und nach dem Neustart erneut prüfen – der temporäre Dienst hat sich selbst entfernt.
- [ ] Der Sitzung als zweiter Supporter (ein Admin) beitreten, je einmal mit beiden Viewern: Beide sehen den Namen des
  anderen und wer Maus und Tastatur hat; *Maus und Tastatur übernehmen* funktioniert in beide Richtungen, auch während der
  andere eine Taste hält. Von beiden aus dem Kunden schreiben: Der andere sieht es auch, mit *(Supporter)*. Den Kunden eine
  Datei schicken lassen: Wer annimmt, bekommt sie sofort, auch wenn der andere noch nicht geantwortet hat. *Sitzung beenden*
  fragt *Für alle beenden?*.
- [ ] Verwaltetes Gerät, an dem niemand angemeldet ist: Auf eine Chatnachricht und eine Datei kommt sofort der Grund.
- [ ] Das Netz des Kunden für etwa 20 Sekunden abschalten: Die Sitzung läuft ohne erneute Zustimmung weiter.
- [ ] Beenden funktioniert von beiden Seiten; die Sitzungsliste zeigt die Sitzung als beendet.
- [ ] Das Programm mit einem abgelaufenen (oder schon benutzten) Code starten: Es bietet *Neuen Code eingeben* an; ein
  dort eingegebener neuer Code aus *Sitzungen* startet die Sitzung ohne neuen Download (Windows und Linux).
- [ ] Das Programm ohne Netz starten: Es bietet *Erneut versuchen* an; mit Netz verbindet es sich dann mit demselben Code.
- [ ] Das Netz des Kunden abschalten und währenddessen *Sitzung beenden* klicken: Das Fenster zeigt das Ende an.
- [ ] Eine Datei an den Kunden senden und den Viewer schließen, bevor er antwortet: Die Frage verschwindet.
- [ ] Windows während einer Sitzung neu starten: Das Programm hält das Herunterfahren nicht auf.
- [ ] Desktop-Viewer: auf *Sitzungen* herunterladen, einmal starten, danach öffnet *Desktop-Viewer* die Sitzung; beim
  ersten Mal fragt er, ob er dem Server vertrauen soll.
- [ ] Verbindungsabbrüche beim Supporter: das Netz des Supporters für etwa zwei Minuten abschalten – beide Viewer
  zeigen innerhalb von 40 Sekunden *Verbindung unterbrochen – neuer Verbindungsversuch …* und verbinden sich selbst neu;
  der Kunde wird nicht erneut gefragt, Maus und Tastatur funktionieren, offene Terminals sind als beendet markiert. Nach
  mehr als drei Minuten bietet der Desktop-Viewer *Erneut öffnen*, das über den Browser ein neues Fenster öffnet.
- [ ] Während einer Sitzung den Computer des Supporters, danach den des Kunden vom WLAN auf einen mobilen Hotspot
  umstellen: Die Sitzung geht innerhalb einer Minute weiter.
- [ ] Während einer Sitzung den Router des Kunden neu starten: Die Sitzung geht weiter.
- [ ] Das Netz des Supporters abschalten, im Browser-Viewer *Sitzung beenden* klicken und es wieder einschalten: Die Sitzung
  endet.
- [ ] Eine große Datei (mehrere hundert MB) über eine langsame Leitung des Supporters (z. B. Handy-Hotspot) in beide
  Richtungen: Sie kommt vollständig an, die Sitzung bleibt verbunden; Abbrechen oder Trennen mittendrin meldet die
  Datei auf beiden Seiten als fehlgeschlagen.
- [ ] Im *Terminal* trennt ein Befehl mit sehr viel Ausgabe (z. B. `Get-ChildItem C:\ -Recurse`) den Viewer nicht.
- [ ] Mit Alt+Tab vom Viewer wegwechseln (Browser- und Desktop-Viewer), zurückkehren und auf dem entfernten Computer in
  einen Editor klicken: Der Klick ist ein normaler Klick (Alt bleibt nicht gedrückt).
- [ ] Browser-Viewer, verbunden: Strg+W oder F5 lässt den Browser nachfragen, bevor er die Seite verlässt; *Auf der
  Seite bleiben* behält die Sitzung. In einem schmalen Fenster (halber Laptop-Bildschirm) steht der Chat unter dem
  Bild. Auf einem Touchscreen lässt sich ein Fenster auf dem entfernten Computer ziehen. *Zwischenablage senden* mit
  leerer Zwischenablage meldet das im Chat.

## 3. Adhoc-Sitzung – Linux

Für jeden Linux-Desktop der Matrix (GNOME unter Wayland und unter X11, KDE, arm64 falls vorhanden):

- [ ] Das AppImage aus dem Portal startet, nachdem es ausführbar gemacht wurde (siehe [Kundenanleitung](customer.md)).
- [ ] Wayland: Der Desktop fragt, welcher Bildschirm freigegeben und ob Fernsteuerung erlaubt wird; danach
  funktionieren Bild und Eingabe. X11: Bild und Eingabe funktionieren ohne Nachfrage.
- [ ] Mit installierten GStreamer-H.264-Plugins ist das Bild flüssiges Video; ohne sie funktioniert es trotzdem
  (Einzelbilder).
- [ ] Chat, Dateien, Zwischenablage und Terminal wie in Abschnitt 2.

## 4. Installierter Agent – Windows (auch Windows Server)

- [ ] Der Admin legt eine Gerätegruppe und ein Registrierungstoken an; der Installationsbefehl auf dem Gerät (als
  Administrator) registriert es; mit *Neue Geräte benötigen Freigabe* wartet es, bis es freigegeben ist.
- [ ] Die Zustimmungsrichtlinien *Jedes Mal fragen*, *Nur benachrichtigen* und *Still* verhalten sich wie in der
  [Administrationsanleitung](administration.md) beschrieben.
- [ ] Nach einem Neustart ist das Gerät ohne Anmeldung wieder online; der Anmeldebildschirm ist sichtbar und bedienbar,
  die Anmeldung aus der Ferne funktioniert.
- [ ] Ist ein Benutzer angemeldet, bietet das Sitzungsfenster Chat, Dateien, Zwischenablage und eine Shell mit dessen
  Rechten.
- [ ] Das *Admin-Terminal* funktioniert nur mit der Berechtigung *Admin-Shell*.
- [ ] In einem Terminal viel Text ausgeben (`dir C:\ /s`) und das Terminal währenddessen schließen: Bild und Chat laufen weiter.
- [ ] Das Netzwerk trennen, sofort *Sitzung beenden* klicken und es nach 20 Sekunden wieder verbinden: Der Supporter kommt nicht
  zurück.
- [ ] Die Deinstallation entfernt den Dienst.
- [ ] Sobald der Release-Schlüssel eingerichtet ist: Der Agent aktualisiert sich selbst auf einen neueren Build.

## 5. Installierter Agent – Linux

- [ ] Das `.deb` installieren und registrieren wie in der Administrationsanleitung beschrieben; der Dienst läuft.
- [ ] Angemeldete X11- und Wayland-Desktops: Bild und Eingabe (unter Wayland fragt der Desktop beim ersten Mal).
- [ ] Wayland: Während der Desktop nach dem Bildschirm fragt, eine Chat-Nachricht schreiben: Der Benutzer sieht sie sofort. Die Freigabe
  in der Anzeige des Desktops beenden: Das Bild verschwindet, und der Viewer meldet, dass es keinen Bildschirm gibt.
- [ ] Niemand angemeldet: Ein X11-Anmeldebildschirm (LightDM, SDDM, GDM ohne Wayland) ist sichtbar und bedienbar. Der
  Wayland-Anmeldebildschirm von GDM ist nicht erreichbar – das ist bekannt und dokumentiert.
- [ ] Während einer Sitzung mehrmals vom X11-Desktop abmelden: Das Bild wechselt zum Anmeldebildschirm, und der Dienst läuft weiter
  (`systemctl status` zeigt keinen Neustart).
- [ ] Root-Terminal mit der Berechtigung *Admin-Shell*.
- [ ] Das Entfernen des Pakets entfernt den Dienst.

## 6. Sitzungsaufzeichnung

- [ ] Eine Gerätegruppe mit Aufzeichnung *Immer*: Das Gerät zeigt, dass die Sitzung aufgezeichnet wird;
  *Admin → Aufzeichnungen* spielt sie ab; Öffnen und Löschen erscheinen im Audit-Log.
- [ ] Aufzeichnung *Optional*: Der Supporter kann *Verbinden und aufzeichnen* wählen; Adhoc-Sitzungen bieten das
  Kontrollkästchen.

## 7. Ergebnismatrix

| Plattform | Adhoc | Installierter Agent | Bemerkungen |
|---|---|---|---|
| Windows 10 22H2 | | | |
| Windows 11 (aktuelle Version) | | | |
| Windows Server 2016 / 2019 / 2022 / 2025 | | | |
| Debian 12 / 13 (GNOME, KDE) | | | |
| Ubuntu LTS (GNOME unter Wayland und unter X11) | | | |
| Linux arm64 (z. B. Raspberry Pi OS 64-bit) | | | |
| Viewer in Chrome/Edge, Firefox, Safari | | – | |
| Desktop-Viewer unter Windows / Linux | | – | |

Android gehört nicht zum ersten Release; es bekommt mit seinem Download eine eigene Checkliste (WORKPLAN 12.5).
