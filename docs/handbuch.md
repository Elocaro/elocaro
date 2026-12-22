# Anwenderhandbuch

Dieses Handbuch ist für Vermieter, die Elocaro benutzen. Betrieb und Installation stehen in [betrieb.md](betrieb.md). Dieselben Anleitungen, dazu häufige Fragen und ein Glossar, stehen in der Anwendung selbst: Benutzermenü → **Hilfe** (`/verwaltung/hilfe`). Mieter finden ihre Hilfe im Portal unter `/portal/hilfe`.

## Erste Schritte

1. **Vermieterprofil** (Einstellungen → Vermieter): Name, Anschrift, Bankverbindung. Sie stehen auf allen Schreiben.
2. **Objekt und Einheiten** (Bestand → Objekte → Neu): das Haus, dann die Wohnungen mit Wohnfläche.
3. **Mieter und Vertrag** (Bestand → Verträge → Neu): Mieter, Mietbeginn, Kaltmiete, Betriebskostenvorauszahlung, Kaution.
4. **Zahlungen** (Bank): Konto anlegen, Umsätze importieren; Elocaro ordnet sie den Forderungen zu.
5. **Mieterzugang** (Personen → Mieter → Portalzugang): damit der Mieter Konto, Dokumente und Meldungen selbst sieht.

Der Einrichtungsassistent auf der Übersicht führt durch die ersten Schritte. Wer schon Daten in einer Tabelle hat, nutzt Einstellungen → Datenimport (Excel-Datei direkt hochladen; erkennt Elocaro die Spalten nicht an den Überschriften, ordnet man sie dort selbst zu); zum Ausprobieren gibt es Beispieldaten (ebenda).

## Aufgaben

| Aufgabe | Wo | Kurz |
|---|---|---|
| Mieter anlegen | Bestand → Personen → Neu | Name, Anrede, Anschrift, E-Mail; danach im Vertrag wählen |
| Zahlung zuordnen | Geld → Bank → Zuordnen | Vorschlag bestätigen; mit Regeln geht es künftig automatisch. Ist die Rechnung schon als Beleg erfasst, wählen Sie den Vorschlag „Rechnung bezahlt“ oder unter „Selbst zuordnen“ die Art „Erfasste Rechnung“ und diesen Beleg: Der Beleg gilt dann als bezahlt und die Kosten zählen nur einmal. Zum Selbst-Zuordnen „Ändern / Aufteilen“ öffnen, die Art wählen (Miete, Rechnung, Kosten, Darlehensrate, Rücklastschrift, Auszahlung) und „Zuordnen“; „Aufteilen“ nur, wenn der Umsatz mehrere Ziele hat. Danach öffnet sich der nächste offene Umsatz; „Künftig so vorschlagen“ macht aus der Zuordnung eine Regel. Barzahlungen im Mieterkonto des Vertrags |
| Kennzahlen eines Objekts ansehen | Bestand → Objekt → Reiter „Kennzahlen“ | Jahr wählen; Rendite, Cashflow, Leerstand und Rückstände samt Rechenweg, dazu auf Klick der Verlauf der letzten fünf Jahre (Tabelle aller Kennzahlen, Diagramm der gewählten) und ein CSV-Export der Kennzahlen. Für die Rendite vorher unter Steuer die Anschaffung erfassen. Darunter das Mieterhöhungspotenzial: dafür am Objekt den Mietspiegel-Wert (€/m²) eintragen; Export als CSV |
| Mietminderung erfassen | Vertrag → Mieterkonto → Reiter „Minderung“ | Mangel, Zeitraum und Quote (Prozent der Bruttomiete) oder Monatsbetrag eintragen, optional das Ticket als Nachweis wählen, dann den Status setzen: „Anerkannt“ bucht je Monat eine Gutschrift, „Bestritten“ bucht nichts, mahnt den einbehaltenen Betrag aber auch nicht. Details: Fachlichkeit → Finanzen |
| Beleg erfassen | Geld → Belege → Beleg erfassen | Rechnung hochladen, Lieferant, Datum und Brutto eintragen und gleich unter „Zuordnung“ Kostenart und Objekt wählen; bei mehreren Kostenarten den Betrag aufteilen. Die Anzeige unter der Zuordnung nennt, was noch fehlt |
| Nebenkosten abrechnen | Belege, dann Objekt → Abrechnung | Zeitraum, Kostenarten, Verteilung prüfen; Zugang beim Mieter binnen zwölf Monaten nach Ende des Zeitraums. „An alle versenden“ schickt eine E-Mail, Mieter ohne E-Mail-Adresse bekommen einen Brief; „Postbriefe als PDF“ enthält alle Briefe zum Ausdrucken, auch beidseitig |
| Belege für Mieter freigeben | Abrechnung (Liste der Abrechnungen → Abrechnung öffnen) → Reiter „Belege für Mieter“ | Standard: nichts ist freigegeben. Haken setzen und „Auswahl speichern“; die Freigabe lässt sich jederzeit zurücknehmen. Belege können Daten Dritter enthalten, es wird nichts geschwärzt |
| Miete erhöhen | Vertrag → Vertrag → Mieterhöhung | Verfahren wählen; Fristen und Grenzen werden gerechnet, das Schreiben entsteht als PDF |
| Zählerstände | Objekt → Zähler | Ablese-Runde, CSV-Import oder Meldung der Mieter im Portal prüfen und übernehmen. Ist die KI-Auslesung eingerichtet, übernimmt „Zählerstand aus Foto lesen“ den Wert aus dem Foto in das Feld; vergleichen Sie ihn vor dem Speichern. Mieter melden Stand und freiwillig ein Foto unter Portal → Zählerstände und bekommen bei auffälligem Verbrauch einen Hinweis; bis zur Freigabe steht der Stand als „gemeldet“ da. Ab dem 15. Dezember erinnert Elocaro Mieter ohne Meldung per E-Mail, im Kalender steht der Termin zum 31. Dezember |
| Mieterwechsel | Vertrag → Ein- & Auszug → Mieterwechsel | Zuerst die Kündigung erfassen (oder direkt den Auszug bei einvernehmlichem Ende), dann die neue Anschrift. Die Leiste oben zeigt den Stand: Kündigung, Auszug, Zählerstände, Übergabe, Kaution, Bescheinigung, Folgevertrag, Abrechnung |
| Bescheinigungen | Kommunikation → Dokumente → Schreiben an Mieter | Wohnungsgeberbestätigung, Mietbescheinigung, Mietschuldenfreiheit, Kautionsabrechnung |
| Abmahnung, Kündigung, Nachzahlungserinnerung | Kommunikation → Dokumente → Schreiben an Mieter | Vorlagen für Abmahnung, Kündigung wegen Zahlungsverzugs, Eigenbedarfskündigung und Erinnerung an eine Nachzahlung; der Rückstand kommt aus dem Mieterkonto. Rechtsgrundlage und Prüfliste stehen im Vorlagentext (Einstellungen → Vorlagen). Ausgangspunkte, keine Rechtsberatung: vor dem Einsatz rechtlich prüfen |
| Notfallmappe erzeugen | Einstellungen → System → Notfallmappe | Verschlüsselte Datei für Angehörige: Mieter, Konten, offene Posten, Fristen und Ihre Hinweise. Passwort zweimal wählen und getrennt von der Datei aufbewahren; es gibt keine Wiederherstellung |
| Überweisungen vorbereiten | Geld → Bank → Überweisungen | Offene Rechnungen, Mieterguthaben und Kautionen auswählen, Ausführungstag angeben, SEPA-Datei herunterladen und im Online-Banking hochladen. Elocaro überweist nicht selbst und bucht nichts; die Auszahlung ordnen Sie später im Bankabgleich zu. Bucht die Bank mehrere Überweisungen einer Datei als eine Summe, teilen Sie den Umsatz dort auf die Belege auf |
| Kaution buchen | Geld → Bank → Zuordnung, sonst Vertrag → Kaution | Im Bankabgleich die Art „Miete oder Kaution“ (Eingang) oder „Auszahlung an Mieter“ (Rückzahlung) und dort „Kaution: …“ wählen. Beim Verrechnen im Vertrag die Forderung wählen, die damit bezahlt ist |
| Miete per Lastschrift einziehen | Geld → Bank → Lastschriften | Zuerst unter „Mandate verwalten“ das unterschriebene SEPA-Mandat erfassen und im Vermieterprofil die Gläubiger-ID eintragen. Dann offene Mieten wählen, Einzugstag angeben, Datei herunterladen und im Online-Banking hochladen. Mieter vorher ankündigen; Elocaro zieht nicht selbst ein und bucht nichts |
| Interessenten verwalten (Neuvermietung) | Bestand → Interessenten (Modul „Neuvermietung“, standardmäßig aus; unter Einstellungen → Module einschalten) | Interessent je Einheit erfassen, Status setzen (Anfrage, Besichtigung, Selbstauskunft, Zusage, Absage) und Besichtigungstermin eintragen. „Als Mieter übernehmen“ legt die Person an und öffnet den Vertrags-Assistenten mit Objekt und Mieter. Nach einer Absage oder Übernahme löscht Elocaro den Interessenten nach sechs Monaten samt Änderungsprotokoll, ohne Entscheidung sechs Monate nach der letzten Änderung; vergeben Sie die Wohnung an einen Interessenten („Als Mieter übernehmen“), gilt für die übrigen offenen Interessenten der Einheit dieselbe Sechs-Monats-Frist. Das Löschdatum steht in der Liste. Auf der Seite des Interessenten erzeugen Sie einen **Selbstauskunft-Link** (14 Tage, einmal nutzbar, wird nur beim Erzeugen angezeigt); den schicken Sie selbst (z. B. per E-Mail), erst wenn der Interessent die Wohnung mieten möchte, nicht schon zur Besichtigung. Der Interessent füllt ohne Konto ein kurzes Formular aus (mit Datenschutzhinweisen, ohne Einwilligung), danach steht er auf „Selbstauskunft“. Fotos legen Sie je Wohnung und je WG-Zimmer im Reiter „Fotos“ der Einheit bzw. des Zimmers an (bis zu 12, mit Bildunterschrift und Reihenfolge). Über „Exposé erstellen“ (Interessenten) entsteht für eine Wohnung oder ein WG-Zimmer ein PDF mit Daten, Foto des Hauses, diesen Fotos und Kosten (beim Zimmer erst seine Fotos, dann die der WG); „Hinweise prüfen“ vergleicht die Kaltmiete mit der Mietpreisbremse (Vergleichsmiete am Objekt + 10 %, Vormiete, Kappungsgrenze) |
| Änderung rückgängig machen | Einstellungen → System → Aktivität | Jede Änderung steht dort mit Weg (Oberfläche, KI-Assistent, Job, Import) und Konto. Die Liste lässt sich nach Weg und Zeitraum eingrenzen, „Mehr laden“ zeigt Älteres. „Rückgängig“ nimmt Stammdaten (Objekt, Einheit, Person, Vertrag, Zähler) zurück; bricht ab, wenn der Datensatz seitdem geändert wurde. **Buchungen** (Sollstellungen, Zahlungen) werden nicht zurückgenommen, sondern per Korrekturbuchung ausgeglichen |

## So sieht es aus

Umsätze zuordnen (Geld → Bank → Zuordnen): Vorschläge mit Begründung, bestätigen oder ändern.

![Umsätze zuordnen](bilder/umsaetze-zuordnen.png)

Nebenkostenabrechnung (Bestand → Objekt → Nebenkosten → Abrechnungs-Assistent): Schritt für Schritt mit Prüfhinweisen. Im ersten Schritt legen Sie den Zeitraum fest (höchstens zwölf Monate, vorbelegt mit dem Kalenderjahr). Rechnen Sie abweichend ab, etwa vom 01.07. bis 30.06., schlägt Elocaro danach die anschließenden Zeiträume vor und erinnert an deren Fristen; bei Lücken oder Überschneidungen weist der Assistent darauf hin. Wasser, Abwasser, Strom und Gas rechnet Elocaro nach Verbrauch und Tarif (Objekt → Nebenkosten → Versorgungsverträge): Preis je Einheit und Grundpreis eintragen, die Kosten ergeben sich aus den Zählerständen. Abschlagsrechnungen zählen nicht; die Jahresabrechnung des Versorgers erfassen Sie später als Beleg mit der „Art der Rechnung“ „Jahresabrechnung des Versorgers“, sie ersetzt die Berechnung.

![Abrechnungs-Assistent](bilder/abrechnungs-assistent.png)

**Prüfhinweise vor der Freigabe:** Neben den Plausibilitätsprüfungen (Sprünge gegenüber dem Vorjahr, fehlende Kostenarten, Vorauszahlungen) nennt der Assistent, was Mieter erfahrungsgemäß nachfragen: Kostenpositionen ohne Belegdatei und Positionen, die als nicht umlagefähig markiert sind und in der Abrechnung fehlen. Diese Hinweise sind Anregungen zum Prüfen, keine Rechtsaussage, und sperren die Freigabe nicht.

**Die Abrechnung im Mieterportal:** Sobald Sie eine Abrechnung an einen Mietvertrag versendet haben, sehen die Mieter dieses Vertrags sie im Portal unter **Abrechnungen** (auch auf der Startseite und bei den Dokumenten verlinkt). Balkendiagramme zeigen das Ergebnis (Anteil gegen Vorauszahlungen, mit Nachzahlung oder Guthaben samt Betrag), die Anteile je Kostenart und den Vergleich mit dem Vorjahr (Strich = Vorjahr). Die Seite erklärt jede Position in Klartext („1.240,00 € nach Wohnfläche: Ihr Anteil 248,00 €“), vergleicht die Anteile mit der Abrechnung des Vorjahres, die an denselben Vertrag ging, zeigt die von Ihnen freigegebenen Belege und bietet zu jeder Position „Frage zu dieser Position“ an. Die Frage öffnet eine neue Nachricht mit vorbelegtem Betreff; sie ersetzt keinen förmlichen Einwand, die Frist läuft weiter. Mieter sehen nur ihre eigene Abrechnung, nie Werte anderer Parteien. Eine neuere, noch nicht versendete Fassung bleibt verborgen. Im Abrechnungsschreiben steht ein QR-Code zum Portal, wenn unter `Application__BaseUrl` die öffentliche Adresse eingestellt ist und ein Mieter des Vertrags ein Portalkonto hat; der Code führt nur zur Anmeldeseite, er enthält keinen Zugangsschlüssel.

**Mieterportal auf Englisch:** Mieter stellen die Oberfläche des Portals oben rechts über **English** um und über **Deutsch** zurück. Die Wahl wird bei der Person gespeichert und gilt damit auf allen Geräten. Sie können sie auch vorab einstellen: in der Person unter **Weitere Angaben → Sprache im Mieterportal**. Übersetzt sind Menü, Seiten, Hinweise und Auswahlwerte des Portals. Deutsch bleiben Datums- und Betragsformate, Mails, PDF-Schreiben, die Rechenwege der Abrechnung, Hilfefragen und Begriffserklärungen, Anmelde- und Kontoseiten, Fehlermeldungen bei Eingaben sowie alles, was Sie selbst geschrieben haben. Die Verwaltung ist nur auf Deutsch.

Auf dem Handy führt die untere Leiste zu Übersicht, Bestand, Geld und Kommunikation.

![Aufgaben auf dem Handy](bilder/handy-aufgaben.png)

## Notfallmappe

Was geschieht, wenn Sie ausfallen? Die Notfallmappe (Einstellungen → System → Notfallmappe, Recht *System*) ist **eine verschlüsselte Datei**, mit der Angehörige die Vermietung weiterführen können, auch wenn Elocaro oder der Server nicht mehr erreichbar sind.

**Erzeugen.** Tragen Sie unter „Ihre Hinweise“ ein, wen man anrufen soll und wo die Unterlagen liegen (dort **keine Passwörter**: der Text steht wie alle Daten unverschlüsselt in der Datenbank). Wählen Sie ein Passwort mit mindestens 12 Zeichen, geben Sie es zweimal ein und klicken Sie auf „Notfallmappe erzeugen“. Optional legen Sie die unterschriebenen Mietverträge der laufenden Mietverhältnisse bei (die Mappe darf insgesamt höchstens 100 MB enthalten). „Hinweise speichern“ sichert nur die Texte.

**Das Passwort wird nirgends gespeichert.** Wer es verliert, kann die Mappe nicht mehr öffnen; auch Elocaro kann das nicht. Bewahren Sie Datei und Passwort an **getrennten Orten** auf, etwa die Datei bei der Familie und das Passwort im Safe oder beim Notar.

**Öffnen.** Die Datei `elocaro-notfallmappe-JJJJ-MM-TT.html` öffnet sich per Doppelklick in einem aktuellen Browser (Firefox, Chrome, Edge, Safari), ohne Internet und ohne Elocaro. Nach Eingabe des Passworts erscheinen lesbare, druckbare Seiten:

- Erste Schritte: eine allgemeine Checkliste für die ersten 30 Tage (Orientierung, keine Rechtsberatung),
- Ihre Hinweise, Vermieterdaten, Objekte und Einheiten,
- laufende Mietverträge mit Mietern, Kontaktdaten, Miete und Kaution,
- offene Posten, Fristen der nächsten zwölf Monate und offene Aufgaben,
- Konten mit IBAN und Bank (nie Zugangsdaten, PINs oder Schlüssel),
- Dienstleister und Versicherungen aus den Belegen der letzten zwei Jahre (Name und Kostenart),
- Technik: Adresse von Elocaro, Stand der Datensicherung, Hinweise zu Wiederherstellung und Vollexport.

Die Mappe zeigt den **Stand beim Erzeugen**. Erzeugen Sie sie mindestens einmal im Jahr neu; die Startseite erinnert daran, wenn sie noch nie erzeugt wurde oder älter als zwölf Monate ist. Jede Erzeugung steht im Änderungsprotokoll (ohne Passwort).

## KI-Assistent nutzen (optional)

Wenn Ihr Betreiber die MCP-Schnittstelle eingeschaltet hat, können Sie einem KI-Assistenten (z. B. Claude oder GitHub Copilot) **lesenden** Zugriff geben und ihn fragen: „Welche Mieter sind im Rückstand?“ oder „Was steht diese Woche an?“. Unter *Konto & Sicherheit → Zugriffstoken für Integrationen* erstellen Sie dafür ein Token, wählen die Bereiche (Stammdaten, Finanzen) und kopieren es in den Assistenten. Der Assistent sieht nie mehr als Sie selbst und kann nichts ändern; Token lassen sich dort jederzeit widerrufen. Bedenken Sie, dass die gelesenen Daten an den Anbieter des Assistenten gehen. Die Einrichtung für die einzelnen Programme steht in [mcp.md](mcp.md).

## Begriffe

Sollstellung, Offener Posten, Saldovortrag, Umlageschlüssel und weitere Begriffe sind in der Hilfe der Anwendung (Abschnitt „Begriffe einfach erklärt“) beschrieben.

## Hinweis

Vorlagen, Berechnungen und Hinweise sind Arbeitshilfen und keine Rechts- oder Steuerberatung.
