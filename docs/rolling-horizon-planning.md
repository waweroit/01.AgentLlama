# Planowanie kroczące — Rolling Horizon

## Cel

Tryb `RollingHorizon` ogranicza planowanie do najbliższego użytecznego etapu. Agent nie tworzy pełnej mapy drogowej przed poznaniem rzeczywistego stanu workspace. Po wykonaniu segmentu runtime buduje trwały obraz postępu i dopiero wtedy planuje następny blok.

Planowanie kolejnego etapu nie jest zwykłym krokiem planu. Jest operacją kontrolną wykonywaną przez `TaskExecutionCoordinator` na granicy segmentu.

## Przepływ

```text
utworzenie segmentu
→ wykonanie jego kroków
→ checkpoint PlanSegmentCompleted
→ Progress Snapshot
→ jeżeli segment finalny: Final Goal Audit
→ Completed albo kolejny segment
→ opcjonalny rollover sesji
→ checkpoint PlanSegmentPlanned
```

## Segment

Każda wersja rekordu `Plans` reprezentuje jeden segment:

```text
Plan.Version        — kolejna wersja planu
Plan.SegmentNumber  — numer etapu kroczącego
Plan.SegmentGoal    — mierzalny cel bieżącego etapu
Plan.IsFinalSegment — deklaracja planera, nie automatyczny sukces
Plan.NextPlanningHint
Plan.ProgressSnapshotJson
Plan.Fingerprint
```

Aktywny plan zawiera wyłącznie kroki bieżącego segmentu. Poprzednie plany i kroki pozostają w SQLite i są używane do raportu, recovery, anti-loop oraz auditu końcowego.

## Progress Snapshot

Snapshot zawiera:

- oryginalny cel i workspace,
- wszystkie wcześniejsze segmenty i kroki,
- status oraz wynik każdego kroku,
- dokładne identyfikatory evidence,
- wszystkie tool calle MCP,
- status tool calla, skrót wyniku i błąd,
- nierozwiązane problemy,
- wskazówkę poprzedniego planera,
- numer następnego segmentu.

Nieudana próba narzędzia pozostaje w historii. Nie blokuje automatycznie zadania, jeżeli jej krok został później poprawnie zakończony innym evidence. Statusy `Pending`, `Dispatched`, `UnknownAfterRestart` oraz nierozwiązany `Failed` są traktowane jako otwarte problemy.

## Final Goal Audit

`IsFinalSegment=true` nie kończy tasku bezpośrednio. Po wykonaniu kroków runtime wywołuje osobny prompt `final-goal-audit.txt`.

Audit musi zwrócić:

```json
{
  "goalSatisfied": true,
  "summary": "evidence-based summary",
  "openIssues": [],
  "evidenceRefs": ["tool-..."],
  "nextPlanningHint": null
}
```

Walidacja runtime wymusza:

- brak otwartych problemów przy `goalSatisfied=true`,
- co najmniej jeden problem przy `goalSatisfied=false`,
- dokładne, istniejące identyfikatory evidence,
- zakaz użycia nieudanego lub nierozstrzygniętego tool calla jako dowodu sukcesu,
- citation persisted evidence, gdy snapshot zawiera evidence.

Jeżeli audit stwierdzi brak spełnienia celu, planner otrzymuje otwarte problemy i tworzy kolejny segment.

## Anti-loop

Każdy segment otrzymuje fingerprint znormalizowany z:

```text
Title + Objective + SuccessCriteria
```

Podobieństwo kolejnych segmentów jest liczone jako Jaccard similarity tokenów. Po osiągnięciu `RollingHorizonRepeatedSegmentLimit` task przechodzi do `Blocked` zamiast planować bez końca.

Dodatkowe ograniczenie:

```text
RollingHorizonMaxSegments
```

Po wyczerpaniu limitu task również przechodzi do `Blocked` z zachowanym Progress Snapshot.

## Rollover sesji

Przy `RolloverOnPlanSegment=true` po utworzeniu kolejnego segmentu runtime:

1. zamyka poprzednią `AgentSession` z powodem `PlanSegment`,
2. zapisuje continuation packet i rolling summary,
3. tworzy nową sesję,
4. zapisuje nowy snapshot katalogów MCP,
5. kontynuuje task ze świeżym kontekstem.

Historia pozostaje w SQLite, ale aktywny kontekst opiera się na celu, Progress Snapshot i bieżącym segmencie.

## Konfiguracja

```json
{
  "PlanningMode": "RollingHorizon",
  "RollingHorizonMaxSteps": 5,
  "RollingHorizonMaxSegments": 30,
  "RollingHorizonRepeatedSegmentLimit": 2,
  "RolloverOnPlanSegment": true,
  "FinalGoalAuditEnabled": true
}
```

`PlanningMode=FullPlan` zachowuje wcześniejszy mechanizm. Brak pola `PlanningMode` w starym snapshocie jest interpretowany jako `FullPlan`.

## Checkpointy

Dodane rodzaje:

- `PlanSegmentCompleted`,
- `PlanSegmentPlanned`,
- `FinalGoalAudit`.

Pozwalają odtworzyć granicę segmentu, snapshot wejściowy planera oraz decyzję końcowego auditu.

## UI

Zakładka `Plan` pokazuje:

- numer segmentu,
- wersję planu,
- cel segmentu,
- informację, czy segment jest finalny.

Pole `Task result` agreguje wyniki wszystkich segmentów, także po restarcie aplikacji.
