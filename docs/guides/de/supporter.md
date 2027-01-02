# Handbuch für Supporter

Für alle, die mit MKITS Remote Support Kunden helfen: Sitzungen starten, im Viewer arbeiten und sich mit installierten
Geräten verbinden. Einrichtung und Richtlinien stehen im [Administrationshandbuch](administration.md).

Sie brauchen ein Benutzerkonto auf dem Server Ihrer Organisation (legt Ihr Admin an) und einen aktuellen Browser
(Chrome, Edge, Firefox oder Safari). Anmelden unter der Adresse Ihres Servers, z. B.
`https://support.example.com/account/login`.

## 1. Einem Kunden helfen (Ad-hoc-Sitzung)

1. Öffnen Sie **Sitzungen** und klicken Sie auf **Neue Ad-hoc-Sitzung**. Tragen Sie bei Bedarf eine Notiz ein
   (Ticketnummer, Kundenname) und klicken Sie auf **Sitzungscode erstellen**.
2. Nennen Sie dem Kunden den 8-stelligen Code, z. B. am Telefon. Er gilt **10 Minuten**, funktioniert **einmal** und
   wird Ihnen nur dieses eine Mal angezeigt. Nicht mehr benötigte Codes können Sie widerrufen.
3. Der Kunde öffnet die Startseite Ihres Servers, gibt den Code ein und startet das Support-Programm (siehe
   [Anleitung für Kunden](customer.md)). Das Programm zeigt Ihren Namen und die Adresse Ihres Servers und fragt den
   Kunden um Zustimmung.
4. Klicken Sie unter **Sitzungen** neben der Sitzung auf **Öffnen**; der Viewer öffnet sich in einem neuen Tab
   (benannt nach Ihrer Notiz oder dem Computer des Kunden). Die Liste aktualisiert sich selbst, Sie sehen also, wenn
   sich der Kunde verbindet. Sobald der Kunde zugestimmt hat, sehen Sie den Bildschirm.
5. **Vergleichen Sie den Sicherheitscode** in der oberen Leiste des Viewers mit dem im Fenster des Kunden – zumindest,
   wenn es um Sensibles geht. Sind beide gleich, ist die Verbindung zwischen Ihnen beiden Ende-zu-Ende verschlüsselt –
   nicht einmal der Server kann mitlesen. Weichen sie ab, beenden Sie die Sitzung.
6. Wenn Sie fertig sind, klicken Sie auf **Sitzung beenden** und zur Bestätigung innerhalb von fünf Sekunden auf
   **Wirklich beenden?** (ebenso in der Sitzungsliste). Auch der Kunde kann jederzeit beenden; das Programm schließt
   sich dann und hinterlässt keine Installation.

Mehrere Supporter können in derselben Sitzung arbeiten: Admins können jeder Sitzung beitreten, bei einem verwalteten Gerät
alle mit einer Berechtigung dafür. Der Kunde sieht alle, die verbunden sind. Maus und Tastatur kann immer nur einer von
Ihnen benutzen. Die obere Leiste zeigt, wer das ist und wer noch dabei ist; mit **Maus und Tastatur übernehmen** bekommen
Sie beides, und Ihr Kollege erfährt es. Öffnen Sie die Sitzung in einem zweiten Fenster, hat das neue Fenster beides.
Sie alle sehen den ganzen Chat ab Ihrem Beitritt, auch was ein Kollege dem Kunden schreibt – gekennzeichnet mit
*(Supporter)*. Eine Datei, die der Kunde schickt, wird jedem von Ihnen angeboten. **Sitzung beenden** beendet sie für alle,
der Knopf fragt dann *Für alle beenden?*; um nur selbst zu gehen, schließen Sie das Fenster.

## 2. Arbeiten im Viewer

| Werkzeug | Funktion |
|---|---|
| **Bildschirm** | Klicken Sie in den Bildschirm, um ihn zu bedienen: Maus, Mausrad und Tastatur gehen an den entfernten Computer (Tastaturbelegung der Gegenseite). Der Kunde sieht Ihre Mausbewegungen. Strg+W, F5 und Zurück behält der Browser für sich; solange die Verbindung steht, fragt er nach, bevor er die Seite schließt oder neu lädt. Auf Touchscreens gehen Wischgesten als Ziehen an den entfernten Computer. |
| **Monitor** | Monitor wählen, wenn der entfernte Computer mehrere hat. |
| **Bildqualität** | *Geringe Bandbreite* (10 Bilder/s) für langsame Verbindungen, *Ausgewogen* (15 Bilder/s, Standard), *Beste Qualität* (30 Bilder/s, schärfer). Der Viewer nutzt H.264-Video, wo Browser und entfernter Computer es unterstützen, sonst Einzelbilder. |
| **1:1** | Zeigt den entfernten Bildschirm in Originalgröße zum Scrollen; sonst wird er ans Fenster angepasst. |
| **Vollbild** | Zeigt den Viewer auf dem ganzen Bildschirm. In Chrome und Edge gehen dann alle Tasten an den entfernten Computer – auch Alt+Tab, die Windows-Taste, Strg+W und Esc; zum Verlassen Esc gedrückt halten (oder erneut *Vollbild* klicken). |
| **Strg+Alt+Entf, Win, Alt+Tab, Druck** | Tastenkombinationen, die sonst Ihr eigener Computer abfangen würde. Strg+Alt+Entf braucht den Administratormodus (ad hoc) oder einen installierten Agent. |
| **Chat** | Textnachrichten mit dem Kunden. Liegt der Viewer im Hintergrund, zeigt der Tab (Desktop-Viewer: das Fenster), wie viele Nachrichten und angebotene Dateien eingegangen sind, z. B. *(2)*. |
| **Dateien** | *Datei senden* – oder Dateien auf den Viewer ziehen, bis zu zehn auf einmal – bietet dem Kunden eine Datei an; er muss annehmen, sie landet in seinem Ordner *Downloads*. Sie gilt als gesendet, sobald der Rechner des Kunden bestätigt hat, dass er sie unbeschädigt gespeichert hat; konnte er das nicht (Datenträger voll), wird die Übertragung als fehlgeschlagen gemeldet. Dateien des Kunden erscheinen mit *speichern*. Es werden bis zu drei Dateien gleichzeitig empfangen; der Browser hält sie bis zum Speichern im Arbeitsspeicher und nimmt daher insgesamt höchstens 2 GB an (Dateien bis 4 GB: Desktop-Viewer verwenden). Eine deshalb abgelehnte Datei wird im Chat gemeldet. |
| **Zwischenablage** | *Zwischenablage senden* überträgt Ihren Text in die Zwischenablage des entfernten Computers, *Zwischenablage des Kunden kopieren* holt seinen (der Browser fragt eventuell um Erlaubnis). *Zwischenablage tippen* tippt Ihren Text Zeichen für Zeichen – für den Windows-Anmeldebildschirm, Benutzerkontensteuerung und andere Felder, in die man nicht einfügen kann (bis zu 4096 Zeichen). Text, den der Kunde während der Sitzung kopiert, kommt von selbst an – außer Passwörtern, die sein Passwortmanager als geheim kennzeichnet. |
| **Terminal** | Eine Kommandozeile auf dem entfernten Computer (PowerShell unter Windows, die Login-Shell unter Linux) mit den Rechten des angemeldeten Benutzers. Mehrere Terminals sind möglich. Unter Windows braucht es Windows 10 1809 / Server 2019 oder neuer; unter Windows Server 2016 meldet das Terminal *Die Shell konnte nicht gestartet werden*. |
| **Admin-Terminal** | Eine Kommandozeile mit Administratorrechten – SYSTEM unter Windows, root unter Linux. Siehe unten. |

Bildqualität und *1:1* merkt sich der Viewer in Ihrem Browser. Liegt sein Tab im Hintergrund, sendet der entfernte
Computer nur ein Bild pro Sekunde (das schont die Verbindung des Kunden); im Vordergrund geht es sofort wieder mit
voller Bildrate weiter. Eine Sitzung endet nach der maximalen Dauer des Servers (8 Stunden, sofern Ihr Administrator
nichts anderes eingestellt hat); der Viewer warnt 15, 5 und 1 Minute vorher im Chat.

Der Computer des Kunden geht nicht von selbst in den Ruhezustand, solange Sie verbunden sind. Sein Benutzer kann ihn
weiterhin sperren oder in den Ruhezustand versetzen, und eine von der Firma vorgeschriebene Sperre greift weiterhin.

### Administratorrechte

- **Ad-hoc-Sitzungen (Windows):** Der Kunde klickt in seinem Fenster auf **Mit Administratorrechten neu starten** und
  bestätigt die Windows-Abfrage (UAC). Dann sehen und bedienen Sie auch Sicherheitsabfragen, den Sperrbildschirm und
  Strg+Alt+Entf, und das *Admin-Terminal* funktioniert. Der Modus endet mit der Sitzung. Arbeitet der Kunde per
  Remotedesktop, sehen Sie seine Remotedesktop-Sitzung; *Strg+Alt+Entf* wirkt nur direkt am Computer.
- **Installierte Geräte:** Das *Admin-Terminal* braucht die Berechtigung **Admin-Shell (SYSTEM/root)** für die Gruppe
  des Geräts (vergibt Ihr Admin). Ohne sie wird die Anfrage abgelehnt – Sie bekommen nie unbemerkt eine schwächere
  Shell.

### Desktop-Viewer (optional)

Statt des Browsers können Sie unter Windows oder Linux die App **MKITS Viewer** verwenden. Laden Sie sie unten auf der
Seite **Sitzungen** herunter und starten Sie sie einmal (Linux: AppImage vorher ausführbar machen, z. B.
`chmod +x MKITS-Viewer-*.AppImage`) – sie meldet sich für `mkits-viewer://`-Links Ihres Benutzerkontos an. Danach öffnet
**Desktop-Viewer** in der Sitzungs- oder Geräteliste die Sitzung in der App; eine eigene Anmeldung gibt es nicht, die
Weboberfläche übergibt der App einen Einmal-Link.

- Beim ersten Verbinden mit einem Server fragt die App, ob Sie ihm vertrauen. Bestätigen Sie nur, wenn Sie die Sitzung
  selbst in der Weboberfläche dieses Servers geöffnet haben.
- Die App bietet Bildschirm, Maus und Tastatur, Monitore, Bildqualität, Vollbild, Sondertasten, Chat, Dateien (auch
  per Ziehen auf das Fenster) und Zwischenablage. Terminals und die *1:1*-Ansicht gibt es vorerst nur im
  Browser-Viewer; Alt+Tab und die Windows-Taste bleiben dort bei Ihrem eigenen Computer – nutzen Sie die Schaltflächen.
- Empfangene Dateien landen nach Ihrer Zustimmung in Ihrem Ordner *Downloads*.
- Bricht die Verbindung ab, verbindet sich die App bis zu drei Minuten lang selbst neu. Danach klicken Sie auf **Erneut
  öffnen**: Ihr Browser öffnet die Sitzung in der Weboberfläche, die
  die App mit einem neuen Einmal-Link startet (jeder Link gilt einmal), und das alte Fenster schließt sich. Das hilft
  auch, wenn die App meldet, der Link sei nicht mehr gültig: Ein Link gilt eine Minute, und die Frage des Browsers, ob
  er die App öffnen soll, oder der erste Start können länger dauern.

## 3. Installierte Geräte (dauerhafter Zugriff)

Computer mit installiertem Agent erscheinen unter **Geräte**, soweit Ihre Gruppen es erlauben.

1. Wählen Sie das Gerät und klicken Sie auf **Verbinden** (es muss online sein). Ist schon ein Kollege verbunden,
   nehmen Sie mit **Sitzung beitreten** an dieser Sitzung teil.
2. Je nach Richtlinie der Gruppe startet die Sitzung sofort, der angemeldete Benutzer wird nur informiert, oder er wird
   vorher um Zustimmung gefragt (wie bei einer Ad-hoc-Sitzung).
3. Sie arbeiten im selben Viewer wie oben. Was Sie dürfen – ansehen, bedienen, Dateien, Zwischenablage, Terminal,
   Admin-Terminal – hängt von Ihren Berechtigungen für diese Gruppe ab; Schaltflächen für Nicht-Erlaubtes bleiben
   ohne Wirkung.

Niemand angemeldet? (Unter Windows gilt das auch, solange jemand per Remotedesktop arbeitet: Der Agent zeigt die
physische Konsole, keine RDP-Sitzungen – eine Anmeldung dort würde die RDP-Verbindung dieses Benutzers beenden.) Unter Windows sehen Sie den Anmeldebildschirm und können sich anmelden; unter Linux den
Anmeldebildschirm, wenn er unter X11 läuft. Admin-Terminals funktionieren auch ohne angemeldeten Benutzer (unter
Linux alle Terminals). Chat, Zwischenablage, Dateiübertragung und unter Windows normale Terminals brauchen einen
angemeldeten Benutzer: Bis sich jemand anmeldet, meldet ein Terminal „konnte nicht gestartet werden“, eine
gesendete Datei wird sofort zurückgewiesen, und der Chat meldet, dass Ihre Nachricht dort niemand gesehen hat (andere
Supporter in der Sitzung sehen sie). Sobald sich jemand anmeldet, funktioniert das nach etwa 10 Sekunden, und der
Benutzer sieht, dass Sie verbunden sind (außer bei der Richtlinie *Still*). Dasselbe gilt nach einem Benutzerwechsel:
Das Sitzungsfenster wechselt zu dem, der jetzt am Bildschirm sitzt; Terminals und Übertragungen des vorherigen
Benutzers enden.

## 4. Gute Praxis

- Codes nur dem Kunden geben, mit dem Sie gerade sprechen, und nur wenn er ihn braucht.
- Sicherheitscode vergleichen, bevor Sie mit Passwörtern oder sensiblen Daten arbeiten.
- Dem Kunden sagen, bevor Sie Dateien oder Terminals öffnen, und die Sitzung beenden, sobald Sie fertig sind.
- **Aufzeichnung:** Je nach Einstellung Ihrer Organisation wird eine Sitzung immer, nie oder nach Ihrer Wahl aufgezeichnet – *Sitzung aufzeichnen* beim Erstellen des Codes, *Verbinden und aufzeichnen* bei installierten Geräten. Der Kunde erfährt das vor seiner Zustimmung; Admins können Aufzeichnungen abspielen.
- Alles Wesentliche (Sitzungen, Zustimmungen, Dateiübertragungen, Terminals) steht im Audit-Log.

## 5. Probleme lösen

| Problem | Lösung |
|---|---|
| Der Code des Kunden ist „nicht gültig“ oder „abgelaufen“ | Neuen Code erstellen – Codes gelten einmal und 10 Minuten (`Mkits__Sessions__CodeLifetime`). Läuft das Programm beim Kunden schon, klickt er dort *Neuen Code eingeben* (Linux-Terminal: gibt ihn an der Eingabeaufforderung ein); ein neuer Download ist nicht nötig. |
| Das Programm des Kunden meldet, die Verbindung sei nicht sicher (Zertifikat nicht prüfbar) | Datum oder Uhrzeit beim Kunden sind falsch (alter Computer, leere Uhrbatterie) – die Meldung zeigt, worauf der Computer eingestellt ist –, oder ein Firmen-Proxy oder eine Sicherheitssoftware greift in die Verbindung ein – Uhr stellen bzw. von der IT des Kunden den Support-Server von der Prüfung ausnehmen lassen. |
| Der Viewer bleibt bei „Verbinde …“ | Der Kunde hat das Programm noch nicht gestartet oder noch nicht zugestimmt; nachfragen. Nach einer Netzunterbrechung die Seite neu laden. |
| „Verbindung unterbrochen – neuer Verbindungsversuch …“ | Ihre Verbindung ist abgerissen (WLAN-Wechsel, Laptop im Ruhezustand). Der Viewer verbindet sich bis zu drei Minuten lang selbst neu; der Kunde wird dabei normalerweise nicht erneut gefragt. Offene Terminals sind beendet und müssen neu geöffnet werden. |
| „Ihre Anmeldung ist beendet …“ | Sie haben sich abgemeldet (vielleicht in einem anderen Tab), oder Ihr Passwort, Ihre Rolle oder Ihre Zwei-Faktor-Anmeldung wurde geändert. Die Sitzung selbst läuft weiter: Melden Sie sich an und öffnen Sie sie unter *Sitzungen* oder *Meine Geräte* erneut; der Kunde wird wieder gefragt, wenn die Sitzung eine Zustimmung verlangt. |
| „Verbunden, aber der Computer des Kunden liefert gerade kein Bild …“ | Unter Windows ohne Administratorrechte ist eine Sicherheitsabfrage (UAC) oder der Sperrbildschirm offen: Das Bild kommt wieder, sobald der Kunde sie beantwortet hat; um diese Bildschirme selbst zu sehen und zu bedienen, lassen Sie ihn vorher *Mit Administratorrechten neu starten* wählen. Unter Linux mit Wayland hat der Kunde noch keinen Bildschirm ausgewählt oder die Freigabe beendet; oder die Bildschirmübertragung ist abgestürzt; oder niemand ist angemeldet. Der Chat funktioniert weiter: Fragen Sie den Kunden. Hat der Kunde abgelehnt oder die Freigabe beendet, fragt erst eine neue Sitzung wieder; nach einem Absturz genügt es, die Seite neu zu laden. |
| „Windows ignoriert Ihre Klicks und Tasten in diesem Fenster …“ | Das Fenster gehört zu einem Programm mit Administratorrechten (Task-Manager, ein Installationsprogramm); Windows lässt es nur von Programmen mit denselben Rechten bedienen. Bitten Sie den Kunden, *Mit Administratorrechten neu starten* zu wählen oder diesen Schritt selbst zu machen. |
| Das Bild ruckelt | *Geringe Bandbreite* wählen; andere Tabs mit Video schließen. |
| *Admin-Terminal* „nicht verfügbar“ | Ad hoc: Der Kunde muss mit Administratorrechten neu starten. Installiertes Gerät: Berechtigung *Admin-Shell* beim Admin anfragen. |
| Zwischenablage-Schaltflächen tun nichts | Der Browser blockiert den Zugriff; für die Seite erlauben. |
