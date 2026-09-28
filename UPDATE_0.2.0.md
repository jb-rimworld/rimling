**Rimling 0.2.0 – Agenten-, Autopilot- und Spielsteuerungsupdate**

Stand: 28. September 2026. Ausgangspunkt: `2cfe8da2c596ef126b241a766d790f0492734ab0`.

Rimling bekommt mit diesem Update deutlich mehr zusammenhängende Arbeitszeit, einen kompakteren Werkzeugzugang, zusätzliche normale Spielaktionen und ein dauerhaftes Gedächtnis für Aufgaben und Ereignisse. Der Schwerpunkt liegt auf der Kette **beobachten → handeln → Spielrückmeldung prüfen → weiterarbeiten oder gezielt warten**. Die Modelle sollen ihre vorhandenen Fähigkeiten besser einsetzen können.

Die folgende Beschreibung trennt implementiertes Verhalten von erhofften Spieleffekten. Kompilierung und Regressionstests belegen die geprüften Softwareeigenschaften. Sie belegen noch keine höhere Überlebensrate oder bessere Kolonieführung im echten Spiel. Mit diesem Update wurden keine bezahlten Modellbenchmarks gestartet und keine laufenden Spielstände verändert.

**1. Längere, echte Agentenschleifen für OpenRouter, eigene Anbieter und Coding-CLIs**

- Chat und Autopilot werden nicht mehr durch die bisherigen knappen Gesamtgrenzen für Modellrunden, Aktionen und Laufzeit beendet. Ein sinnvoll fortschreitender Autopilot-Zug darf lange arbeiten.
- OpenRouter und eigene Chat-Completions-Anbieter nutzen die ausgebaute C#-Agentenschleife von Rimling. Nach jedem Tool-Ergebnis kann das Modell erneut entscheiden und weitere Werkzeuge verwenden. Ein zusätzlicher OpenCode-Prozess ist dafür nicht notwendig.
- Claude Code, Codex und die übrigen angebundenen CLIs behalten ihre eigenen Agentenabläufe. Rimling übergibt den Spielauftrag und erhält die Spielaktionen über MCP zurück.
- Ein Wechsel des Effort-Werts zerstört nicht mehr pauschal die CLI-Unterhaltung. Codex setzt Effort pro Zug; CLIs mit entsprechenden Startoptionen können den Transport neu starten und die kompatible Unterhaltung fortsetzen.
- Codex kann dringliche Hinweise während eines laufenden Zugs über `turn/steer` erhalten. Der Auftrag enthält die erwartete Turn-ID, damit ein verspäteter Hinweis keinen anderen Zug steuert.
- Eine wegen Ausgabelänge abgebrochene öffentliche Antwort wird als unvollständig behandelt. Die nächste Runde setzt fort, statt den Auftrag als erledigt zu melden. Unvollständig ausgegebene Tool-Aufrufe werden nicht ausgeführt.
- Neue Informationen zählen als Fortschritt. Rimling muss keine unnötige Mutation erzeugen, um eine Erstaktionsfrist einzuhalten. Semantisch unveränderte Wiederholungen werden erkannt; wechselnde Zeitstempel oder zufällige Ergebnis-IDs täuschen keinen Fortschritt vor.

**Erhofftes Verhalten:** Ein Modell kann eine Produktionskette, Baustelle oder Kampfsituation wirklich durcharbeiten und aus Rückmeldungen nachsteuern. Ein höherer Effort gibt ihm mehr Raum, ohne dass ein unabhängiger kleiner Aktionsdeckel die Arbeit vorher beendet.

Es verbleiben ausdrücklich Spieler-Stop, Berechtigungen, finanzielle Nutzerlimits, reale Providergrenzen, ungültig gewordene Spielzustände und Schutz gegen festhängende Kommunikation. Die internen Grenzen fremder CLI-Programme kann Rimling nicht abschaffen.

**2. Ein gemeinsames Effort-Profil steuert den Arbeitsumfang**

Die Verhaltens-Einstellungen bieten `low`, `medium`, `high` und `max`. Eine ausdrücklich ausgewählte CLI-Effort-Stufe hat Vorrang. `xhigh` und `ultra` werden dem größten Betriebsprofil zugeordnet.

| Eigenschaft | Low | Medium | High | Max |
|---|---:|---:|---:|---:|
| API-Ausgabeziel, Token | 4.096 | 8.192 | 16.384 | 32.768 |
| Zielumfang des API-Kontexts, Token | 24.000 | 48.000 | 96.000 | 160.000 |
| Tolerierte Inaktivität, Sekunden | 180 | 300 | 600 | 900 |
| Toleranz wiederholter unveränderter API-Runden | 3 | 5 | 8 | 12 |
| Regulärer Autopilot-Abstand, Sekunden | 60 | 30 | 12 | 5 |
| Automatische Aufgabenprüfung, Spielticks | 5.000 | 2.500 | 1.250 | 600 |

Diese Werte sind Profile, keine Zusage über die Kapazität eines Providers. Ein tatsächlich kleineres Kontext- oder Ausgabelimit wird berücksichtigt. Auf Wunsch bleibt eine manuelle Autopilot-Kadenz möglich. Häufigeres Aufwachen erzeugt keine parallel konkurrierenden Modellzüge. Ereignisse und Gefahren können unabhängig vom regulären Abstand eine passende Fortsetzung auslösen.

OpenRouter liefert bekannte Kontext-/Ausgabegrenzen aus dem Modellkatalog. Reasoning-Parameter werden nur entsprechend bekannter Unterstützung gesendet. Eigene Anbieter erhalten explizite Einstellfelder für Kontext, Ausgabe und gegebenenfalls den gewünschten Reasoning-Parametertyp. Das vermeidet Vermutungen allein aus Modellnamen.

**Erhofftes Verhalten:** High/Max kann häufig und länger präsent sein; Low bleibt zurückhaltender. Pausierter Autopilot kann entsprechend der vorhandenen Nutzeroption weiterarbeiten. Eine vom Modell erbetene Ruhephase endet spätestens für eine profilabhängige Überprüfung.

**3. Höchstens elf direkt angebotene Tools, vollständiger interner Werkzeugbestand**

Der statisch geprüfte Bestand umfasst jetzt **139 registrierte Werkzeuge**. API und MCP bieten davon zunächst höchstens elf Einstiegspunkte an:

`discover_tools`, `describe_tool`, `invoke_tool`, `get_tool_result`, `get_overview`, `get_screen`, `list_maps`, `notebook`, `schedule_wakeup`, `colony_tasks`, `stop_temporary_autopilot`.

Die tatsächliche Liste hängt vom aktuellen Scope ab. Rimling sucht eine passende Aktion, lädt ihr genaues Schema und führt sie aus. Bestehende externe Clients können weiterhin konkrete Werkzeugnamen direkt aufrufen.

- Die interne Werkzeugzahl muss nicht mehr unter 128 bleiben.
- Neue oder modbezogene Funktionen müssen nicht in jedem Request sämtliche Schemas mitliefern.
- Der konkrete Aufruf wird vor Berechtigungs- und Freigabeprüfungen aufgelöst. Auch verschachtelte Batch-Aufrufe können dadurch keine mächtigere Aktion als harmlose Katalogabfrage tarnen.
- Argumenttypen und bekannte Schema-Anforderungen werden zentral geprüft.
- Fehler unterscheiden unter anderem ungültige Argumente, veraltete Zustände, Berechtigungen und blockierte Spielhandlungen.
- Große Ergebnisse bleiben gültiges JSON. Vollständige Inhalte lassen sich über Ergebnisreferenzen und Seiten nachladen, statt mitten in einer JSON-Struktur abgeschnitten zu werden.
- Reine Leseabfragen werden zentral als `changed=false` ausgewiesen.

**Erhofftes Verhalten:** Modelle mit kleinerem Werkzeugangebot können mehr Spielfunktionen zuverlässig finden. Weniger Schema-Ballast lässt mehr Kontext für die Kolonie. Der zusätzliche Discovery-Schritt kostet bei unbekannten Funktionen einen Aufruf, erspart dafür das dauerhafte Mitsenden des gesamten Katalogs.

**4. Lager-Mods bekommen einen tatsächlich ausführbaren Bedienweg**

Das neue `manage_storage` liest und verändert Lager über die normalen RimWorld-Verträge. Das umfasst Lagerzonen, Regale und Mod-Container, die `IStoreSettingsParent` implementieren.

| Aktion | Implementierte Wirkung |
|---|---|
| `list` / `inspect` | Lager, tatsächliche Belegung, Filter, Priorität, Gruppen, deklarierte Kapazität, vorhandene Strominformation und Umgebungstemperatur lesen. |
| `configure` | Item-/Kategorie- und Spezialfilter, Qualitäts-/Zustandsbereiche und Priorität einstellen. |
| `copy` | Einstellungen eines vorhandenen Lagers übernehmen. |
| `link` / `unlink` | Native kompatible Lagergruppen verknüpfen oder trennen; ab RimWorld 1.5. |

Eigene Containerrestriktionen bleiben wirksam. Eine deklarierte Stapelkapazität wird ausdrücklich von tatsächlich beobachteter Belegung unterschieden. Umgebungstemperatur beweist keine interne Mod-Kühlung.

Die Wissenseinträge für mehrere Storage-Mods wurden auf diese Funktionen umgestellt. Falsche Rezepte, etwa Lagerfilter über Kolonisten-Richtlinien zu bearbeiten, wurden korrigiert. Ein neuer Wissens-Linter prüft strukturierte Rezepte gegen registrierte Tools und deren Schemas. Wissensherkunft und tatsächliche Bedienbarkeit werden getrennt ausgewiesen; ein früherer Ladetest bedeutet keine geprüfte Mod-Aktion.

`WorkforceCatalog` berücksichtigt neben Menschen auch beobachtete Arbeitsakteure und bietet Erweiterungspunkte für Mod-Kapazität. Unbekannte Maschinenleistung wird als unbekannt ausgewiesen. Die bisherigen harten Bau-/Pflanzarbeitsblockaden wurden in Hinweise umgewandelt; normale Spielregeln bleiben unverändert.

**Erhofftes Verhalten:** Rimling soll ein geeignetes vorhandenes Mod-Lager konfigurieren und seine Nutzung kontrollieren können. Es soll Roboter oder andere Arbeiter nicht allein deshalb ignorieren, weil sie keine menschlichen Kolonisten sind. Automatische Unterstützung jeder beliebigen Storage-Mod ist damit noch nicht garantiert.

**5. Mehr Zugang zu Ideology, Royalty, Biotech und mehreren Karten**

| Neuer bzw. erweiterter Zugang | Umsetzung und Grenze |
|---|---|
| `get_gameplay_context` | Lebende Informationen zu Ideologie, Memes/Precepts, Rollen, Eignung, Ritualen, Genen und Fähigkeiten. |
| `pawn_abilities` | Verfügbare gelernte Fähigkeiten lesen und normale Fähigkeitjobs mit nativen Ziel-, Ressourcen- und Cooldownprüfungen auslösen. Welt- und mehrstufige Spezialfähigkeiten brauchen eigene Adapter. |
| `manage_rituals` | Rituale mit Ziel, Rollen, Qualitäts-/Folgeinformationen planen und über den nativen Ablauf starten. Ausführung für unterstützte normale Dialoge in RimWorld 1.6. |
| `manage_mechs` | Vorhandene kontrollierte Mechs Gruppen zuordnen, native Arbeits-/Lade-/Abschalt-/Escortmodi und Ladeschwellen bedienen. Keine erschlichene Kontrolle oder zusätzliche Bandbreite. |
| `royal_permits` | Eigene Permits und Optionen lesen; bekannte native Karten-Permits mit aktuellen Ehrenkosten, Cooldown, Zielprüfung und gegebenenfalls bestätigter konkreter Konsequenzwarnung benutzen. |
| `list_maps` / `map_id` | Geladene Karten adressieren und unterstützte Operationen dort ausführen, ohne die Kamera des Spielers umzuschalten. Native UI-Zielabläufe dürfen weiterhin die sichtbare Karte verlangen. |
| `CapabilityRegistry` | Einzelne Spieloperationen ausdrücklich als verfügbar, blockiert oder nicht unterstützt melden; registrierbare Adapter für Mods. |

Die bereits vorhandene normale Ideology-Rollenzuweisung über `set_pawn_options` wurde eingebunden; sie wurde nicht erst durch dieses Update erfunden.

Prompt und Playbook priorisieren konkrete Nutzerwünsche, Ideologie, Traits, Gene, Fähigkeiten, Karte und Modmöglichkeiten. Pauschale Vorgaben zu Menschenfleisch, Schlafzeiten und einer festen kleinen Schützenzahl wurden entfernt bzw. durch situationsbezogene Planung ersetzt. Wiki- und Beobachtungsnutzung richten sich stärker nach fehlender Information als nach festen kleinen Abfragequoten.

**Erhofftes Verhalten:** Eine Kannibalen-Ideologie, Nachteulen, vorhandene Psycasts, Mech-Arbeitsleistung oder eine Nebenkarte sollen tatsächlich andere Entscheidungen ermöglichen. Zusätzliche Informationen verbessern zunächst die Handlungsgrundlage; das Modell muss sie im konkreten Spiel sinnvoll auswählen.

**6. Aufgaben, native Aufträge und Ereignisse überleben einzelne Züge**

`colony_tasks` speichert strukturierte Vorhaben im Spielstand: Ziel, Karte, Abhängigkeiten, planerische Ressourcenreservierungen, Zustand, nächste Prüfung, Frist, Beobachtungen und Blocker. Reservierungen sind Planungsdaten; sie entziehen RimWorld keine Gegenstände und erzeugen keine Ressourcen.

Ein Abschluss benötigt beobachtbare Erfolgskriterien. Unterstützt sind beispielsweise ein wirklich vorhandenes Gebäude an einer bestimmten Position, abgeschlossene Forschung, ein geforderter Warenbestand oder ein tatsächlich versorgter bzw. sicherer Pawn. Ein Modell kann nicht einfach `completed` setzen und damit die Prüfung umgehen. Leere oder unbekannte Kriterien gelten nicht als Erfolg.

Native Pawn-Aufträge erhalten dauerhafte Statusdatensätze mit stabiler Job-ID. Nach dem Laden wird nur der exakt passende aktuelle oder wartende Job wieder zugeordnet. Verschwindet ein Auftrag ohne beobachteten nativen Erfolg, lautet sein Zustand `unknown`. Unterbrechung und Fehlschlag bleiben von Abschluss getrennt. Verzögerte Munitions-/Undraft-Nachaktionen prüfen erneut die Spielgeneration.

Weitere Korrekturen:

- Ein Forschungswecker ohne explizite Def bindet jetzt das beim Anlegen aktuelle Projekt.
- Ein Bauwecker kontrolliert die gebundenen Baustellen und fertigen Gebäude. Abgerissene oder abgebrochene Blaupausen erfüllen ihn nicht.
- Wecker behalten ihre Kartenbindung.
- Eine dauerhafte, quittierbare Ereignisliste ersetzt für Autopilot die kurzlebige Verluststelle für nicht dringende Signale. Unveränderte Meldungen erzeugen keine ständigen erneuten Weckereignisse.
- Nutzerpräferenzen werden bei vollem Speicher nicht mehr still durch Abschneiden alter Zeilen entfernt. Autopilot schreibt Arbeitsnotizen in Notizbuch/Aufgaben statt in die verbindlichen Nutzerpräferenzen.
- Auch Notizbuch und Lehren melden einen vollen Speicher ausdrücklich, statt ältere Notizen heimlich zu löschen. Die Speichergrößen wurden erweitert.
- Die medizinische Telemetrie zählt einen verstorbenen Patienten oder einen lediglich ins Bett gebrachten, unversorgten Pawn nicht als erfolgreich gesichert.

**Erhofftes Verhalten:** Weniger wiederholte Starts derselben Vorhaben, weniger falsche Erfolgsmeldungen und gezielteres Nachfassen nach Bau, Behandlung, Forschung oder Ausrüstung. Größere Aufgaben sollen nicht mit dem Ende einer Modellantwort aus dem Blick geraten.

**7. Kontext wird nachvollziehbar verdichtet**

Alte vollständige öffentliche Modell-/Tool-Transaktionen können zu Ergebnisbelegen mit Namen, Status, IDs und Archivverweisen verdichtet werden. Ursprünglicher Auftrag, geschützter System-/Basiskontext und offene Aufruf-/Ergebnispaare bleiben erhalten. Die Verdichtung erfindet keine Zusammenfassung interner Modellgedanken.

Passt schon der geschützte Auftrag nicht in das Modellfenster, meldet Rimling die Grenze ausdrücklich. Es entfernt dann nicht still die Nutzeranforderungen. Abrufarchive gelten für die aktuelle Spielgeneration und sind ein Arbeitsspeicher mit Ablauf/Verdrängung; dauerhafte Projekte gehören in `colony_tasks`, langfristige Nachvollziehbarkeit in den Audit-Trace.

Erforderliche signierte Provider-Fortsetzungsdaten bleiben ausschließlich im flüchtigen Protokollzustand und beim erzeugenden Modell. Sie gelangen weder in den Trace noch in öffentliche Kontextarchive. Ein Modellfallback darf diesen Zustand nicht blind an ein anderes Modell schicken.

**8. Zentrales eingebautes Debugging ohne Modellgedanken**

Der neue öffentliche Ereignistrace liegt standardmäßig hier:

```text
Rimling/Debug/Saves/<save-lineage-id>/
  sessions/<session-id>/
    ... Manifest und rotierende events-*.jsonl
```

Wenn der Modordner nicht beschreibbar ist, wird `RimWorld-SaveData/Rimling/Debug/Saves` verwendet. Pfad und Schreibfehler sind in den erweiterten Einstellungen sichtbar. SaveAs und Autosaves derselben Kolonie teilen die Herkunfts-ID; nach jedem Laden entsteht eine neue Sitzung.

Erfasst werden bereinigte öffentliche Inputs/Systemkontext, Modellantworten, angeforderte und tatsächlich aufgelöste Tools, Argumente, erfolgreiche und fehlgeschlagene Ergebnisse, Rückmeldungen des Spiels, Aufgaben-/Jobzustände, Zeit-/Kartenbezug, Modell/Effort und verfügbare Nutzungsdaten. IDs verbinden Sitzung, Run, Zug, Runde, Request und Tool-Aufruf. Verspätete Ergebnisse bleiben dem ursprünglichen Spielstand zugeordnet.

**Nicht aufgezeichnet werden private Reasoning-/Thinking-/Analysis-Inhalte, opaque Reasoning-Signaturen oder rohe Provider-Envelopes.** Filter wirken rekursiv, auch für JSON als String und entsprechend markierte Textblöcke. Schlüssel und Tokens werden redigiert. Öffentliche Spielpläne und Ergebnisberichte bleiben auswertbar. Ein Provideradapter darf interne Gedanken nicht fälschlich als öffentlichen Antworttext deklarieren.

Die Schreibarbeit läuft asynchron. Aufbewahrung: höchstens zehn Spielstand-Herkunftslinien, 25 MiB pro Segment, 250 MiB pro Linie und 2,5 GiB insgesamt; das Menü hat eine separate Spur. Überlauf, Schreibausfall oder entfernte alte Segmente werden kenntlich gemacht. Aktive Dateien werden geschützt; dadurch kann die Bereinigung vorübergehend aufgeschoben werden. Historische alte Logs wurden nicht gelöscht.

Für CLI-Anbindungen dokumentiert Rimling die tatsächlich sichtbare CLI-Grenze. Interne Providerrequests, interne Verdichtung oder unsichtbare Runden innerhalb von Claude Code/Codex werden nicht als beobachtet ausgegeben. Bei hartem Prozessabbruch können zuletzt gepufferte Ereignisse verloren gehen; der Trace ist kein transaktionales Replay des gesamten Spiels.

**9. Die Auswertung wurde belastbarer gemacht**

Der versionierte Autopilot-Harness liest alte und neue rotierende Traces, einschließlich großer mehrteiliger Ereignisse. Fehlende Outcome-Daten werden `unknown`, Lücken oder unpassende Vergleichsbedingungen `invalid`. Tiere erhöhen nicht mehr die Zahl neu gewonnener Kolonisten.

Vergleiche berücksichtigen den exakten Save, die tatsächlich verwendete Modell-ID, Einstellungen, geladene Assemblies und Start-/Raidbedingungen. Optional hasht `--fixture-root package.id=/modpfad` vollständige Moddateien außerhalb des laufenden Spiels. Ohne vollständige Belege behauptet der Harness keine vollständig verifizierte Vergleichbarkeit. Die früheren Claude-Aufzeichnungen wurden dadurch nicht nachträglich zu gleichartigen Modellbenchmarks erklärt.

**10. Verifikation und verbleibende Spielabnahme**

Der abschließende Stand wurde in einem isolierten Git-Arbeitsbaum gebaut und geprüft:

| Prüfung | Ergebnis |
|---|---|
| Release-Build RimWorld 1.6 | Erfolgreich, 0 Fehler |
| Release-Build RimWorld 1.5 | Erfolgreich, 0 Fehler |
| Release-Build RimWorld 1.4 | Erfolgreich, 0 Fehler |
| PlanningChecks | 28 bestanden |
| RuntimeChecks | 38 bestanden |
| ToolChecks | 26 bestanden |
| TraceChecks | 46 bestanden |
| Bestehende AutopilotChecks | 42 bestanden, einschließlich lokalem HTTP/SSE und Abbruchverhalten |
| Python-Regressionssuite | 19 bestanden |
| Statischer Werkzeugcheck | 139 eindeutige interne Tools; höchstens 11 direkt exportiert |
| Wissensprüfung | 975 gültige Dateien; 16 strukturierte Rezepte geprüft |
| Neue EN/DE-Texte und Mod-Metadaten | XML gültig, 14 korrespondierende neue Schlüssel, Version 0.2.0 |
| Git-Diff | Keine Whitespace-Fehler |

Damit sind **199 ausführbare Regressionchecks/Tests** erfolgreich. Die C#-Prüfprojekte nutzen produktive Logik mit gezielten Spiel-/Provider-Testumgebungen; die Traceprüfung schreibt echte temporäre Dateien. Die Runtimeprüfung enthält einen Verlauf mit 45 Modellrunden zur Kontextverdichtung. Das ist kein 45-ründiger echter Modelllauf.

Die finalen DLLs wurden nach allen C#-Änderungen erzeugt. Bestehende Compilerwarnungen zu veralteter API bzw. unerreichbarem Code bleiben; zusätzlich konnte NuGet im eingeschränkten Netzwerk seinen Vulnerabilityindex nicht abrufen. Die Builds selbst sind erfolgreich. Der Loopback-Test benötigte lokale Socket-Freigabe, kontaktierte aber keinen Modellanbieter.

Buildhashes und der maschinenlesbare Prüfüberblick stehen in `Rimling_Update_Verifikation_2026-09-28.json`.

Bereits implementiert, aber noch im echten Spiel abzunehmen sind insbesondere: Laden während eines laufenden Pawn-Auftrags, Kartenwechsel während eines Modellzugs, tatsächliche Einlagerung in mehreren Storage-Mods, Fähigkeitskosten, Permit-Warnungen, Ritualrollen/-qualität, Pausenfreigabe und langfristige Trace-Rotation unter Unity/Mono.

Bewusst sichtbare Funktionsgrenzen: spezielle Anomaly-Studien/Rituale, Odyssey-Gravship-Flugabläufe, beliebige fremde Mod-Dialoge und Ritualausführung auf 1.4/1.5 besitzen noch keinen vollständigen nativen Aktionsadapter. Generische Werkzeuge decken dort Teile ab. Mod-Kühlung, dynamische Containerlimits und autonome Maschinenproduktion erfordern bei abweichenden Schnittstellen ebenfalls Adapter. Spielübergreifende Lehren bleiben lesbare Notizen mit Anwendbarkeitsanweisung; sie sind noch keine vollständig automatisch nach Modkonfiguration gefilterte Wissensdatenbank.

Das Update erweitert damit alle zentralen Architekturbausteine aus der Analyse. Eine vollständige Beherrschung sämtlicher DLC- und Modmechaniken sowie der reproduzierbare Leistungsvergleich aktueller Modelle bleiben separate, noch nicht erbrachte Nachweise. Diese Grenzen werden im Spiel als Fähigkeitenstatus und im Bericht benannt, statt unerreichbare Aktionen vorzutäuschen.

Nach Installation lädt RimWorld die neuen Assemblies beim nächsten regulären Start über Steam. Ein bereits laufendes Spiel verwendet bis dahin weiterhin seine geladene alte Assembly.
