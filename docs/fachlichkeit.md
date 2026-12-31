# Fachlichkeit & Anforderungen

Anforderungen und Fachmodell. Rechtliche Hinweise sind Umsetzungshinweise, **keine Rechtsberatung**.

## Ausgangslage

Elocaro ist auf diesen Zuschnitt ausgelegt:

- Wohnhäuser mit mehreren Wohneinheiten, auch **WGs mit Einzelverträgen je Zimmer**. Beliebig viele Objekte sind verwaltbar.
- Alleineigentum ist der Normalfall. Eigentümer je Objekt mit Anteilen (Miteigentum nach Bruchteilen) lassen sich erfassen; ohne Eintrag gehört das Objekt dem Vermieter allein.
- Keine WEG-Verwaltung, keine Gewerbeeinheiten.
- **Zentrale Heizung (Gas/Öl)** und zentrales Warmwasser, wahlweise mit Wärmemengenzähler je Wohnung; Abrechnung **selbst** (kein Messdienst).
- Zähler: Wasserzähler je Wohnung, Hauptzähler, Allgemeinstrom; Funkzähler nur über den Import.
- WG-Zimmer zahlen eine **Pauschale** und bekommen keine Nebenkostenabrechnung.
- Keine Altdaten-Migration; der Start erfolgt im laufenden Jahr (Import per CSV ist möglich).

## Nutzer & Rollen

| Rolle | Zugriff | Login |
|---|---|---|
| **Admin** (Eigentümer) | Alles | Lokales Konto + 2FA (TOTP) |
| **Verwalter** (Partner/Familie) | Alles außer Benutzer-/Systemverwaltung (konfigurierbar) | Lokales Konto + 2FA |
| **Hausmeister** | Tickets, Aufgaben, Objekte (ohne Finanzen/Mieter-Personendaten außer Kontakt) | Lokales Konto oder Magic Link |
| **Handwerker** | Nur die ihm zugewiesenen Tickets | Magic Link (zeitlich begrenzt) |
| **Mieter** | Eigene Verträge, Dokumente, Tickets, Aushänge des Hauses | Magic Link per E-Mail |
| **Eigentümer** (Miteigentümer eines Objekts) | Nur lesend: eigene Objekte und der eigene Anteil an der Anlage V | Lokales Konto + 2FA (TOTP) |

## Domänenmodell (Kern)

```
Objekt (Haus) 1─n Einheit (Wohnung) 1─n Zimmer (optional, für WG)
      │                 │                    │
      │                 └──── Mietobjekt ────┘   (Einheit ODER Zimmer ist vermietbar)
      │                           │
      │                      Mietvertrag n─m Mieter
      │                           ├─ Mietbestandteile (Kaltmiete, NK-VZ, HK-VZ, Pauschale, Stellplatz) mit Gültigkeit
      │                           ├─ Mietmodell: Standard | Index | Staffel
      │                           ├─ Personenanzahl (zeitabhängig)
      │                           └─ Kaution (nur Betrag + Notiz)
      ├─ Zähler (Haupt-/Unter-/Wärmemengen-/Allgemeinstrom) ─ Zählerstände (mit Foto)
      ├─ Kostenposition (BetrKV-Kostenart, Betrag, Zeitraum, Beleg, §35a-Anteil)
      ├─ Darlehen (Tilgungsplan), AfA-Basis, Erhaltungsaufwand
      └─ Dokumente, Tickets, Aushänge
Konto ─ Umsatz ─ Zuordnung ─ Sollstellung (Offener Posten)
```

- Flächen: Wohnfläche je Einheit/Zimmer und Gemeinschaftsflächen. Heizfläche kann abweichen.
  - Objekt: Gesamtfläche und Gemeinschaftsfläche (Treppenhaus, Keller …).
    Der Objekt-Tab *Flächen* listet zusätzlich die Wohnflächen der Einheiten (Grundlage der Umlage; fehlende Fläche wird als „wird mit 0 verrechnet“ markiert). Gesamt- und Gemeinschaftsfläche fließen nicht in die Abrechnung ein.
  - Einheit: Wohnfläche (WoFlV, Umlage nach Fläche) und Heizfläche (Grundkosten Heizung; leer = Wohnfläche).
  - WG-Zimmer: Zimmerfläche und Anteil an den Gemeinschaftsflächen der WG (Küche, Bad, Flur); Umlagefläche = Summe.
  - Plausibilität (Hinweis, kein Fehler): Σ Wohnflächen + Gemeinschaftsfläche ≤ Gesamtfläche; Σ Zimmer-Umlageflächen ≤ Wohnfläche der WG.
- Vermietbar ist eine Einheit ohne Zimmer oder ein einzelnes WG-Zimmer. Hat eine Einheit Zimmer, wird sie nur noch zimmerweise vermietet.
- **Mietvertrag:** 1..n Mieter (gesamtschuldnerisch) und optional Bürgen; Beginn, Befristung (§ 575 BGB) oder Ende nach Kündigung; Fälligkeit am n-ten Werktag (Standard 3., § 556b), Zahlungsart, Kaution (Betrag + Notiz).
- **Kündigung (§ 573c BGB):** Zugang bis zum 3. Werktag zählt den Monat mit; Mieter 3 Monate (vertraglich änderbar), Vermieter 3/6/9 Monate nach 0/5/8 Jahren. Für diese Frist zählt der Samstag als Werktag (BGH, Urteil vom 27.4.2005, VIII ZR 206/04). Fällt der 3. Werktag selbst auf einen Samstag, rechnet Elocaro bis zum nächsten Werktag (§ 193 BGB); der BGH hat das offengelassen, sicher ist nur der Zugang bis zum Samstag. Bei der Fälligkeit der Miete zählt der Samstag nicht (BGH VIII ZR 291/09). Bundesweite Feiertage sind nie Werktage.
- **Mieterwechsel:** Auszug (letzter Tag, neue Anschrift der Mieter ab dem Folgetag) → Zählerstände → neuer Vertrag ab dem Folgetag. Zeiten ohne Vertrag sind Leerstand.
- Alle Werte mit **Gültigkeitszeitraum** (Fläche, Miete, Personen, Schlüssel), damit Abrechnungen historisch korrekt sind.
- Geld als `decimal`, Rundung kaufmännisch auf Cent erst am Ende einer Position.

## Mietmodelle

- **Standardmiete:** Erhöhung auf die ortsübliche Vergleichsmiete (§558 BGB). Prüft 15 Monate Wartezeit und 1 Jahr seit der letzten Erhöhung, Kappungsgrenze 20 % bzw. 15 % (konfigurierbar je Gemeinde) in 3 Jahren. Begründung: Mietspiegel oder 3 Vergleichswohnungen. Zustimmung des Mieters nötig, mit Fristen.
- **Indexmiete (§557b):** Anpassung nach VPI (Destatis, Basis 2020=100), frühestens 12 Monate nach der letzten Anpassung, Erklärung in Textform. Wirksam ab dem übernächsten Monat. Neue Miete = Miete × VPI neu ÷ VPI alt, auf Cent gerundet; die Prozentänderung wird mit einer Nachkommastelle angezeigt.
- **Staffelmiete (§557a):** Staffeln mit Datum und Betrag, werden automatisch zu Sollstellungen.
- **Pauschale (WG-Zimmer):** Betriebskostenpauschale. Erhöhung nur, wenn sie vertraglich vorbehalten ist (§560 Abs. 1), und nur bei gestiegenen Kosten. Elocaro stellt intern dennoch **Ist-Kosten der WG-Wohnung den Pauschaleinnahmen gegenüber**.

> ⚠️ **Hinweis Heizkosten bei WG-Pauschale:** Die HeizkostenV hat Vorrang vor vertraglichen Vereinbarungen (§2 HeizkostenV). Eine Pauschale, die Heizung und Warmwasser abdeckt, ist bei zentraler Heizung grundsätzlich nicht zulässig. Mieter können dann die Heizkosten um 15 % kürzen (§12). Ausnahme ist nur das selbst bewohnte Zweifamilienhaus. **Empfehlung:** rechtlich prüfen lassen. Eine Alternative wäre eine verbrauchsabhängige Abrechnung der WG-Wohnung über deren Wärmemengenzähler, verteilt auf die Zimmer nach Fläche. Elocaro soll beide Varianten abbilden können.

## Betriebskostenabrechnung (BetrKV, §556 BGB)

- Kostenarten nach **§2 BetrKV** (Nr. 1–17): Grundsteuer, Wasser, Entwässerung, Heizung, Warmwasser, verbundene Anlagen, Aufzug, Straßenreinigung/Müll, Gebäudereinigung/Ungeziefer, Gartenpflege, Beleuchtung (Allgemeinstrom), Schornsteinfeger, Sach-/Haftpflichtversicherung, Hauswart, Antenne/Breitband (Umlage seit 1.7.2024 nur noch eingeschränkt), Wäschepflege, Sonstige (vertraglich benannt).
- **Umlageschlüssel** je Kostenart und Objekt mit Gültigkeit ab Stichtag: Wohnfläche, Heizfläche, Personen (Personentage), Einheiten, Verbrauch (Zähler eines Typs), direkte Zuordnung, fester Prozentsatz je Einheit. Ein **Vorwegabzug** (Prozent oder Jahresbetrag) wird vor der Umlage abgezogen und bleibt beim Vermieter. Der Jahresbetrag gilt je Kostenart einmal (auch wenn direkt zugeordnete Kosten mehrere Einheiten betreffen) und wird bei einem Abrechnungszeitraum unter einem Jahr tagesanteilig gekürzt (150 € im Jahr, 181 Tage: 74,38 €). Eigene Unterarten einer Kostenart (z. B. Gebäudeversicherung unter Nr. 13) sind möglich.
- **Vertragliche Umlagefähigkeit:** je Vertrag lässt sich festlegen, welche Kostenarten vereinbart sind (Standard: alle). Nicht vereinbarte Kostenarten trägt der Vermieter.
- **WG-Wohnung:** *Pauschale* (Zimmer erhalten keine Abrechnung, Ist-Kosten werden intern den Pauschalzahlungen gegenübergestellt) oder *auf die Zimmer verteilt* (nach Zimmerfläche inkl. Anteil Gemeinschaftsfläche).
- **Rechenregeln:** Kosten werden nach ihrem Leistungszeitraum tagesanteilig dem Abrechnungsjahr zugeordnet (jahresübergreifende Rechnungen werden geschnitten). Ein Mieterwechsel teilt tagesgenau, bei Verbrauch über die Zwischenablesung (fehlt sie, wird interpoliert und im Protokoll markiert). Leerstand (auch ein leeres WG-Zimmer) trägt der Vermieter; im Personenschlüssel zählt ein leeres Mietobjekt als eine Person. Es werden nur **tatsächlich gezahlte** Vorauszahlungen angerechnet. Die Rundung erfolgt auf Cent mit Restcent-Verteilung, sodass Mieteranteile plus Vermieteranteil genau die Kosten ergeben. Jede Zahl ist im Rechenprotokoll mit Formel, Werten und Ergebnis nachvollziehbar.
- **Zeitanteilig** nach Tagen bei Mieterwechsel. **Leerstand trägt der Vermieter.**
- **Nicht umlagefähige Kosten** (Verwaltung, Instandhaltung) werden erfasst, aber nicht umgelegt (sie gehen in die Steuer).
- **Abrechnungsinhalt:** Gesamtkosten je Kostenart, Verteilerschlüssel mit Erläuterung, Anteil des Mieters, Vorauszahlungen, Saldo. Dazu der **§35a-EStG-Ausweis** (Arbeitskostenanteile haushaltsnaher Dienstleistungen/Handwerker).
- **Frist:** 12 Monate nach Ende des Abrechnungszeitraums (§556 Abs. 3). Danach sind Nachforderungen ausgeschlossen, daher Erinnerungen: ab Oktober des Folgejahres im Dashboard, dringlicher 6, 4 und 2 Wochen vor dem 31.12., nach Ablauf als verstrichen markiert. Guthaben der Mieter bleiben auch nach der Frist fällig.
- **Offene Vorauszahlungen:** Beim Versand werden Vorauszahlungen des Abrechnungszeitraums, die der Mieter nicht gezahlt hat, mit dem Ergebnis ausgeglichen (Gutschrift „Ausgleich offener Vorauszahlungen“ im Mieterkonto, im Schreiben und im Versandprotokoll vermerkt). Gefordert wird nur das Ergebnis der Abrechnung (Kosten − gezahlte Vorauszahlungen), nicht zusätzlich der Rückstand; die offenen Vorauszahlungen erscheinen danach weder in Offene Posten noch im Mahnvorschlag. Bei einem Guthaben mindert sich so nichts stillschweigend. Nach Ablauf der Frist (§ 556 Abs. 3 BGB, Nachzahlung nicht mehr geltend gemacht) wird nichts ausgeglichen.
- Nach der Abrechnung: **Vorschlag zur Anpassung der Vorauszahlung** (§560 Abs. 4); er steht im Abrechnungsschreiben und wird erst nach Bestätigung ein neuer Mietbestandteil. Kosten aus einem Teil des Jahres (Einzug im Jahr, Abrechnungszeitraum unter 12 Monaten) werden dafür auf 365 Tage hochgerechnet.
- **Plausibilitätsprüfung** vor der Freigabe (Abrechnungs-Assistent): Summe der Anteile plus Leerstand = Gesamtkosten, Zähler vollständig, Zeiträume lückenlos, Kostenvergleich zum Vorjahr (Grenze einstellbar, Standard ±20 %), fehlende wiederkehrende Kostenarten, nicht vereinbarte Kostenarten, Vorauszahlungen gegen Soll. Fehler verhindern die Freigabe, Warnungen müssen bestätigt werden.
- **Freigabe und Korrektur:** Eine freigegebene Abrechnung ist unveränderlich. Änderungen erzeugen eine neue Fassung mit Begründung und Differenz-Abrechnung je Mieter; nach Ablauf der Frist sind zusätzliche Forderungen daraus ausgeschlossen (außer bei unverschuldeter Verspätung).
- **Pauschale (WG):** Ist-Kosten gegen Pauschale sind eine interne Auswertung; die Differenz je Monat ist der Vorschlag für eine Erhöhung nach §560 Abs. 1.

## Heizkostenabrechnung (HeizkostenV) & CO₂-Kosten (CO₂KostAufG)

> ⚠️ **Keine Rechtssicherheit.** Die Rechenwege folgen der Heizkostenverordnung und dem CO2KostAufG nach bestem Verständnis. Die hinterlegten Tabellen (CO₂-Stufen, Gradtagszahlen) sind **versionierte Daten mit dem Status „Stand/prüfen“**: Sie wurden nicht gegen die amtlichen Quellen geprüft und müssen es vor dem Versand einer Abrechnung werden. Die Oberfläche weist an jeder Stelle darauf hin (Einstellungen, Vorschau, Warnungen im Rechenprotokoll).

**Festlegungen** (zugleich die Standardwerte):

| Frage | Festlegung / Standardwert |
|---|---|
| Wärmezähler im Warmwasserkreis? | **Ja** – er bestimmt die Aufteilung Heizung/Warmwasser (§ 9). Je Objekt wählbar; ohne Zähler greift die Formel Q = 2,5 · V · (t_w − 10) mit Faktor und Temperatur (Standard 60 °C) als Einstellung |
| Warm- und Kaltwasser je Wohnung? | **Getrennt gezählt** (Zählertypen Warmwasser und Kaltwasser). Das Warmwasser (m³) verteilt die Warmwasserkosten |
| Energieträger | **Gas**, kWh laut Rechnung des Versorgers (Menge und Einheit am Beleg). **Heizöl** als zweite Möglichkeit je Objekt: Verbrauch = Anfangsbestand + Lieferungen − Endbestand (Tankzähler), bewertet mit gewichtetem Durchschnitt oder FIFO |
| Verteilschlüssel | **70 % nach Verbrauch, 30 % Grundkosten** (Heizfläche; beim Warmwasser Wohnfläche). Je Objekt zwischen **50 und 70 %** wählbar; 100 % Verbrauch ist nicht zulässig und wird abgelehnt (§ 7 Abs. 1, § 8 Abs. 1 HeizkostenV) |

- **Gesamtkosten der Anlage** (§ 7 Abs. 2): Brennstoff, Betriebsstrom, Wartung, Abgasmessung (Schornsteinfeger), Reinigung, Zählermiete/Eichung und die CO₂-Kosten laut Lieferant. Am Beleg ordnet die „Art der Heizkosten“ die Position zu. Kostenart 6 (verbundene Anlage) wird nach § 9 aufgeteilt, Kostenart 4 nur Heizung, Kostenart 5 nur Warmwasser.
- **Aufteilung Heizung/Warmwasser (§ 9):** Anteil Warmwasser = Wärmemenge des Warmwassers ÷ Brennstoffenergie. Die Wärmemenge kommt vom Wärmezähler im Warmwasserkreis, ersatzweise aus der Formel. Die Brennstoffenergie ist die Menge in kWh am Beleg (Öl: Verbrauch aus dem Tankbestand × 10 kWh/l, Wert einstellbar). Heiz- oder Brennwert von Menge und Formelfaktor müssen zusammenpassen (Hinweis im Rechenprotokoll).
- **Verteilung Heizung:** x % nach Wärmemenge (kWh je Wohnung), Rest nach Heizfläche × Tage. **Warmwasser:** x % nach Warmwasserverbrauch (m³), Rest nach Wohnfläche × Tage. Leerstand und Wohnungen mit Pauschale trägt der Vermieter; der Verbrauch leerstehender Wohnungen wird mitgemessen.
- **Mieterwechsel (§ 9b):** Zwischenablesung hat Vorrang. Fehlt sie, wird der Verbrauch der Wohnung beim Heizen nach **Gradtagen** der gewählten Wetterstation des Deutschen Wetterdienstes (Monatswerte nach VDI 3807, automatisch abgerufen; ohne gewählte Station der Platzhalter `2026-stub`, **Stand/prüfen**), beim Warmwasser nach Tagen auf die Nutzer verteilt, jeweils mit Warnung. Die Grundkosten laufen ohnehin tagesgenau.
- **Kürzungsrecht § 12 (15 %):** Wird ein Mietvertrag nicht verbrauchsabhängig abgerechnet (z. B. WG-Pauschale), warnt die Vorschau mit dem möglichen Kürzungsbetrag. Verträge mit „Heizkosten verbrauchsabhängig“ trotz Pauschale erhalten eine Heizkostenabrechnung ohne Betriebskostenanteile.
- **CO₂-Stufenmodell:** kg CO₂ ÷ m² Wohnfläche des Gebäudes ÷ Jahr (aus der Brennstoffrechnung, inklusive Warmwasser) → 10 Stufen (unter 12 kg/(m²·a) bis ab 52) → Vermieteranteil 0, 10, 20 … 80, 95 %. Der Vermieteranteil an den CO₂-Kosten wird von den Heizkosten der Mieter abgezogen und als eigene Zeile „CO₂-Kosten: Vermieteranteil (Abzug)“ mit Stufe und Berechnung ausgewiesen; der Vermieter trägt den Betrag (nicht umlagefähig, Übergabe an M4 folgt). Der Ausstoß je m² wird auf eine Nachkommastelle gerundet und dann eingestuft (§ 5 Abs. 1 Satz 3 CO2KostAufG; 11,95 wird 12,0 und gehört zur Stufe 2, Grenzwerte gehören zur höheren Stufe). Bei einem Abrechnungszeitraum unter einem Jahr werden die Stufengrenzen tagesanteilig gekürzt (Satz 4); die Vorschau zeigt den gleichwertigen Jahreswert. Aufgeteilt wird nur in Abrechnungszeiträumen, die am oder nach dem 1.1.2023 **beginnen** (§ 11 Abs. 2); ein Zeitraum 1.7.2022 bis 30.6.2023 hat keine Aufteilung.
- **Sonderfälle** (Denkmalschutz/Milieuschutz, sehr effizientes Gebäude, möglicherweise nicht erfasstes Gebäude) werden je Objekt gekennzeichnet und nur als **Warnung** ausgewiesen, nicht gerechnet.
- **Verrechnung:** Die Heizkostenvorauszahlungen aus dem Mieterkonto werden mit den Heizkosten abzüglich CO₂-Abzug verrechnet (Nachzahlung/Guthaben getrennt von den Betriebskosten).
- **UVI (§6a)** entfällt, da die Zähler nicht fernablesbar sind. Bei Umrüstung auf Funkzähler wird das Pflicht.
- **Fernablese-Pflicht:** Heiz- und Warmwasserzähler in den Wohnungen müssen nach der HeizkostenV fernablesbar sein (Frist für den Bestand laut Quellen: 31.12.2026, Rechtsstand prüfen). Am Zähler gibt es das Feld „Fernablesbar“. Elocaro zeigt je Objekt eine Aufgabe und einen Eintrag im Fristenkalender, solange Zähler nicht umgerüstet sind, und in der Abrechnungsprüfung (Schritt Zähler) einen Hinweis auf ein mögliches Kürzungsrecht nach § 12 HeizkostenV bei Zeiträumen nach der Frist. Die Berechnung ändert das nicht.

> ❓ **Noch zu prüfen (rechtlich):** vertraglich vereinbarter Verbrauchsanteil über 70 % (§ 10 HeizkostenV lässt ihn zu, die Einstellung lehnt ihn ab), Ersatzverfahren bei Geräteausfall (§ 9a HeizkostenV, nicht gerechnet: ein fehlender Verbrauch ist ein Fehler), Kürzungsrechte von 3 % (§ 12 Abs. 1 Satz 2 und 3 HeizkostenV, nicht ausgewiesen), hälftige Teilung bei Nichtwohngebäuden (§ 8 CO2KostAufG, nicht gerechnet), Zusammenspiel von CO2KostAufG und gemischt genutzten Gebäuden, Sonderregeln für Denkmalschutz und Milieuschutz, Brennwert- bzw. Heizwertbezug der Formel in § 9 Abs. 2 sowie ob die Gradtage des DWD (Station nahe dem Objekt) für die Verteilung nach § 9b genügen.

## Finanzen

- **Sollstellungen** monatlich aus den Mietbestandteilen. **Offene Posten** je Mieter.
- **Kennzahlen je Objekt und Jahr** (Objekt → Reiter „Kennzahlen“, MCP `get_property_key_figures`): Nettomietrendite ((Kaltmiete − nicht umlagefähige Kosten) ÷ (Kaufpreis + Kaufnebenkosten), nur mit erfasster Anschaffung), Cashflow (Einnahmen − Ausgaben ohne AfA, vor und nach Tilgung), Leerstandsquote (unvermietete Tage ÷ Einheitentage der vermietbaren Einheiten) und Rückstandsquote (heute offene Posten des Jahres ÷ im Jahr fällige Sollstellungen). Einnahmen und Kosten kommen aus der Anlage V des Jahres (Zuflussprinzip), Zinsen und Tilgung aus den Darlehen (Anteil des Objekts); jede Zahl zeigt ihren Rechenweg. Auf Klick („Verlauf der Kennzahlen anzeigen“) zeigt eine Tabelle alle vier Kennzahlen der letzten fünf Jahre und ein Diagramm der gewählten Kennzahl, die Kennzahlen dieser Jahre gibt es als CSV unter `/verwaltung/objekte/{id}/kennzahlen.csv`. **Mieterhöhungspotenzial** (im selben Reiter, MCP `get_rent_potential`, CSV unter `/verwaltung/objekte/{id}/mieterhoehungspotenzial.csv`): Am Objekt trägt man den Mietspiegel-Wert (€/m² Kaltmiete für eine typische Wohnung) ein. Je laufendem Vertrag mit Standardmiete ergibt sich die Vergleichsmiete aus Wert × Wohnfläche, die Kappungsgrenze aus der Miete vor drei Jahren plus 20 % (15 % im angespannten Markt, § 558 Abs. 3 BGB); zulässig ist der niedrigere Betrag, das Potenzial die Differenz zur heutigen Miete. Dazu zeigt die Zeile, was begrenzt (Vergleichsmiete oder Kappungsgrenze), und den frühesten Zugang des Erhöhungsverlangens samt Wirksamkeitstag (Wartefristen des § 558 Abs. 1, nie vor heute). Gewerbeeinheiten und Stellplätze erscheinen nicht (der Mietspiegel gilt nur für Wohnraum). Index- und Staffelmieten und Verträge ohne erfasste Wohnfläche sind „nicht bewertbar“. Von der Zeile führt „Erhöhung vorbereiten“ in den Mieterhöhungs-Assistenten. Der Wert ist eine Eingabe, kein Abruf aus dem Mietspiegel der Gemeinde; die Prüfung im Assistenten bleibt maßgeblich.
- **Mietminderung (§ 536 BGB):** Je Vertrag ein Vorgang mit Mangel, Zeitraum, Quote in Prozent oder Monatsbetrag, Verweis auf das Ticket und Status (angekündigt, anerkannt, bestritten, beendet). Grundlage der Quote ist die **Bruttomiete** einschließlich der Vorauszahlungen (BGH, Urteil vom 6.4.2005, XII ZR 225/03); Teilmonate werden tagesanteilig gerechnet und einmal auf Cent gerundet, ein Monatsbetrag übersteigt nie die Miete des Monats. Der Mieter muss den Mangel anzeigen (§ 536c BGB); als Beginn trägt man deshalb in der Regel den Tag der Anzeige ein. Wirkung: *anerkannt* → je Monat eine **Gutschrift** (eigene Zeile im Mieterkonto, negative Sollstellung, zahlt auf die Miete des Monats und nicht auf ältere Gebühren), die Miete selbst und damit die Betriebskostenabrechnung bleiben unverändert; *bestritten* → keine Gutschrift, der Rückstand bleibt im Konto sichtbar, der einbehaltene Betrag wird aber nicht gemahnt, mit keinen Verzugszinsen belegt und nicht als Rückstand gemeldet (Offene Posten, Aufgabe, Kennzahlen); *angekündigt* → keine Wirkung; *beendet* → eine zuvor anerkannte Minderung gilt bis zum letzten Tag weiter. Gutschriften zählen im Mieterkonto nicht als Zufluss (nur Zahlungen). Das ist eine Arbeitshilfe, keine Rechtsberatung: ob und wie hoch gemindert werden darf, hängt vom Einzelfall ab.
- **Bankimport:** CSV (bankspezifische Profile), CAMT.053, MT940 und **FinTS/HBCI** (Abruf mit TAN/Decoupled).
- **Zuordnung:** Benutzerregeln (Gegen-IBAN, Name, Verwendungszweck → Kostenart/Objekt, Mietverhältnis oder „privat“) gelten vor der automatischen Bewertung (IBAN, Name, Betrag, Verwendungszweck mit Wohnung und Monat) → Vorschlag mit Begründung → Bestätigung, Änderung oder Aufteilung in der Eingangsliste „Umsätze zuordnen“.
  - **Eingänge:** Teilzahlungen bleiben offen, Überzahlungen werden Guthaben auf dem Mieterkonto, Sammelzahlungen für mehrere Monate gleichen die Forderungen der Reihe nach aus (oder bestimmte Forderungen gezielt).
  - **Ausgaben:** Umsatz → Kostenposition (Kostenart, Objekt, Leistungszeitraum, umlagefähig ja/nein) → Beleg (vorhandenen verknüpfen oder neu anlegen; „Zahlungen ohne Beleg“ zeigt, wo die Datei noch fehlt). Ein Umsatz lässt sich auf mehrere Kostenarten aufteilen; die Teile ergeben immer genau den Umsatzbetrag.
  - **Rücklastschrift:** Bucht die Bank eine Lastschrift zurück (mangelnde Deckung, Widerspruch des Mieters), ordnen Sie den negativen Umsatz als **Rücklastschrift** der früheren Zahlung desselben Mieterkontos zu (unter „Selbst zuordnen“ die Art „Rücklastschrift“). Die Zahlung gilt damit als nicht geleistet: Beide Buchungen bleiben im Mieterkonto sichtbar (Zeile „Rücklastschrift“), scheiden aber aus der Verrechnung aus; die Forderungen, die sie getilgt hatte, sind wieder offen (Offene Posten, Mahnwesen, nächste Lastschrift). Der Betrag der Rückbuchung darf die Zahlung um die Bankgebühr übersteigen; dieser Überschuss (oder ein eingegebener Betrag) wird dem Mieter als Forderung „Rücklastschriftgebühr“ berechnet, sofern die Gebühr vom Mieter zu tragen ist. Für Anlage V und DATEV ist die stornierte Zahlung weder Einnahme noch Auszahlung. Die Zahlung lässt sich nur einmal stornieren; ändern oder löschen kann man sie erst, wenn die Zuordnung der Rücklastschrift rückgängig gemacht ist. Der Abgleich schlägt die Zuordnung vor, wenn der Text eine Rückbelastung nennt (z. B. „Rücklastschrift“, „Rückbelastung“, „Return“) und eine frühere Zahlung zum Betrag passt (Gebühr bis 25 €).
  - **Rückgängig machen** ist jederzeit möglich (Umsatz wird wieder offen, abgeleitete Zahlungen/Positionen entfallen); alles steht im Änderungsprotokoll.
- **Mahnwesen halbautomatisch:** ein täglicher Job erkennt Rückstände je Mietverhältnis und **schlägt** die nächste Stufe vor (Zahlungserinnerung → 1. Mahnung → 2. Mahnung); Brief und E-Mail entstehen erst **nach Freigabe**. Eine Zahlung vor der Freigabe entfernt den Vorschlag. Nach der 2. Mahnung werden deren Posten nicht weiter gemahnt, spätere Rückstände beginnen wieder mit der Zahlungserinnerung; ebenso Posten, deren Zahlung erst nach der letzten Mahnung als Rücklastschrift zurückging. Karenztage, Wartezeiten, Zahlungsfrist, Mindestbetrag, Mahngebühren (nur tatsächliche Kosten) und Verzugszinsen (§ 288 Abs. 1 BGB: Basiszinssatz, von Hand gepflegt, + 5 Prozentpunkte; bei Teilzahlungen läuft der Zins auf den bezahlten Teil nur bis zum Zahlungstag; der wegen einer strittigen Minderung einbehaltene Teil bleibt zinsfrei) sind einstellbar. Je Mietverhältnis lässt sich eine **Mahnsperre** setzen (z. B. Ratenvereinbarung). Weist auf eine Kündigungsrelevanz hin (§ 543 Abs. 2 Nr. 3 BGB: Rückstand von zwei Monatsmieten bzw. über zwei Termine mehr als eine Monatsmiete), ohne zu automatisieren. Die Texte sind eine Basisvorlage, die rechtlich geprüft werden muss.
- **Belege:** Upload als PDF/Foto, **OCR/KI-Auslesung** (konfigurierbarer Provider: Keiner (Standard), Claude API oder lokal über Ollama; nur als Vorschlag, den der Nutzer bestätigt; Tesseract ist (noch) nicht angebunden), Zuordnung zu Kostenart/Objekt/Zeitraum, Verknüpfung mit dem Bankumsatz. Belege sind unveränderlich archiviert (SHA-256), Löschung nur logisch.

## Steuer

- **Anlage V** je Objekt und Jahr: Mieteinnahmen, vereinnahmte Umlagen, Werbungskosten (Schuldzinsen aus Tilgungsplan, AfA, Erhaltungsaufwand sofort oder verteilt §82b EStDV, Grundsteuer, Versicherung, Verwaltung …). Zeilennummern sind **je Steuerjahr** konfigurierbar. Zuflussprinzip (§11 EStG, 10-Tage-Regel).
- **AfA:** Bemessungsgrundlage (Kaufpreis minus Grund und Boden + Nebenkosten), Satz 2 / 2,5 / 3 %, zeitanteilig im Anschaffungsjahr. Je Objekt werden Kaufdatum, Kaufpreis, Anschaffungsnebenkosten (Notar, Grundbuch, Grunderwerbsteuer, Makler), Anteil Grund und Boden und Baujahr erfasst. Die Nebenkosten werden im selben Verhältnis wie der Kaufpreis auf Gebäude und Grund und Boden verteilt. Der Satz ist überschreibbar (z. B. kürzere Restnutzungsdauer per Gutachten), eine Sonder-AfA nach § 7b EStG ist als zusätzlicher Satz für einige Jahre möglich. Im Anschaffungsjahr zählen volle Monate ab dem Anschaffungsmonat (Kauf am 15.7. → 6/12). Nachträgliche Herstellungskosten werden mit dem Gebäude abgeschrieben. Instandsetzungs- und Modernisierungskosten der ersten drei Jahre nach dem Kauf, die 15 % der Gebäude-Anschaffungskosten (netto) überschreiten, lösen eine Warnung zu anschaffungsnahen Herstellungskosten aus (§ 6 Abs. 1 Nr. 1a EStG). Bewegliche Wirtschaftsgüter (z. B. Einbauküche, üblich 10 Jahre) haben eine eigene Nutzungsdauer. Der Abschreibungsplan zeigt AfA und Restbuchwert je Jahr.
- **Darlehen:** Je Darlehen werden Bank, Nummer, Betrag, Auszahlung, Sollzins, Rate (oder Anfangstilgung), Ratenfolge (monatlich/vierteljährlich), Zinsbindung, Sondertilgungen und der Anteil Vermietung erfasst. Der Tilgungsplan rechnet Zinsen nach 30/360 auf die Restschuld. Die **Jahreszinsbescheinigung** der Bank hat Vorrang vor dem berechneten Wert, weil Banken unterschiedlich runden und Zahlungstermine verschieden behandeln. Als Werbungskosten zählen die Zinsen anteilig zur Vermietung; Disagio, Bereitstellungszinsen und Kosten der Grundschuldbestellung sind im Zahlungsjahr abziehbar, wie die Zinsen aber nur mit dem Anteil Vermietung des Darlehens. Erfassen Sie Schuldzinsen entweder als Beleg oder über das Darlehen; sonst warnt die Anlage V vor der Doppelzählung.
- **Erhaltungsaufwand:** Belegpositionen der Kostenart „Instandhaltung“ sind Erhaltungsaufwand. Je Maßnahme gilt: im Zahlungsjahr sofort abziehen oder gleichmäßig auf 2 bis 5 Jahre verteilen (§ 82b EStDV; 10.000 € auf 4 Jahre = 2.500 € je Jahr). Eine Übersicht zeigt laufende Verteilungen mit Jahres- und Restbeträgen. Gehört der Aufwand zu den Herstellungskosten (u. a. anschaffungsnahe Kosten über 15 %), wird er nicht hier, sondern über die AfA berücksichtigt; die 15-%-Prüfung zählt Belege mit.
- **Anlage-V-Auswertung (Umsetzung):** Je Objekt und Jahr nach Zahlungsdatum (Zuflussprinzip, § 11 EStG; 10-Tage-Regel für wiederkehrende Zahlungen um den Jahreswechsel: Januarmiete, gezahlt am 28.12., zählt zum Folgejahr). Einnahmen: Kaltmiete, vereinnahmte Umlagen und Vorauszahlungen, NK-Nachzahlungen, abzüglich Erstattungen, Sonstiges. Werbungskosten: AfA, Schuldzinsen, Finanzierungskosten, Erhaltungsaufwand (inkl. Verteilungsbeträge), Grundsteuer, umlagefähige Betriebskosten, Versicherungen, Verwaltung, Fahrtkosten, Kontoführung, Sonstiges. Jeder Betrag ist bis zum Einzelbeleg bzw. Mieterkonto nachvollziehbar. Bei verbilligter Vermietung (§ 21 Abs. 2 EStG) wird die ortsübliche Jahresmiete je Objekt und Jahr erfasst: unter 50 % werden die Werbungskosten anteilig gekürzt; von 50 % bis unter 66 % ebenfalls, solange die Totalüberschussprognose nicht als positiv bestätigt ist; ab 66 % ist der Abzug voll.
- **Export:** PDF/CSV-Ausfüllhilfe zeilengenau, **DATEV-Buchungsstapel (EXTF)** mit konfigurierbarem Kontenmapping.
- **Später:** ELSTER-Direktübermittlung via ERiC (Hersteller-ID nötig).

## Dokumente (PDF aus Vorlagen)

NK-/Heizkostenabrechnung, Mietvertrag, Zimmervertrag (WG), Mieterhöhung (Vergleichsmiete/Index), Staffelinfo, Pauschalenanpassung, Zahlungserinnerung/Mahnung, Übergabeprotokoll Ein-/Auszug (mit Zählerständen und Fotos), Kautionsquittung. Vorlagen sind editierbar, mit Platzhaltern und versioniert.

## Kommunikation & Fristen

- **E-Mail (SMTP)** für Dokumentversand, Magic Links und Benachrichtigungen.
- **Fristen-Erinnerungen:** Der Fristenkalender (`/verwaltung/fristen`) sammelt abgeleitete Fristen ohne Eingabe: NK-Abrechnungsfrist (§ 556 Abs. 3 BGB), Vertragsende bzw. Befristung, Staffeltermine, frühester Termin für Mieterhöhung (§ 558 BGB) und Indexanpassung (§ 557b BGB), Zinsbindungsende, Eichfristen der Zähler (Wasser 6 J., Wärme 5 J.), Ablauf von Energieausweis und Versicherungen. Dazu kommen von Hand eingetragene, wiederkehrende Wartungen (Rauchmelder, Heizungswartung, Schornsteinfeger, Trinkwasser-/Legionellenprüfung, Dachrinnen, Spielplatz) mit Nachweis beim Erledigen. Erinnerungen kommen per E-Mail zum einstellbaren Vorlauf, montags als Wochenübersicht, und als iCal-Abo für den eigenen Kalender (geheimer Link).
- **Mieterportal:** Dokumente einsehen, Schadensmeldung/Tickets (mit Fotos, Status, Zuweisung an Hausmeister/Handwerker), Nachrichten/Aushänge.
- **Zählerablesung** macht der Admin mobil (responsive Erfassungsmaske mit Foto).

## Datenschutz (DSGVO)

Umsetzung in Elocaro: Auskunft je Person als JSON-Download (Personenakte → „DSGVO-Auskunft“), Zugriffsprotokoll beim Öffnen von Personenakten, Vorschlagsliste unter *Stammdaten → Datenschutz* (10 Jahre nach Ende des letzten Vertrags, Personen ohne Vertrag nach 12 Monaten), Anonymisierung entfernt die Daten endgültig, auch aus dem Änderungsprotokoll. Gelöscht wird nie automatisch.

Verarbeitungsverzeichnis-Vorlage, Datenexport je Person (Auskunft Art. 15), Löschkonzept (Fristen nach Vertragsende, Aufbewahrungspflichten beachten), Audit-Log für Zugriffe und Änderungen, verschlüsselte Backups.
