# Baza danych LlamaAgent

## Silnik

Projekt używa `Microsoft.Data.Sqlite` i jawnego SQL.

Przy starcie wykonywane są:

```sql
PRAGMA foreign_keys=ON;
PRAGMA busy_timeout=5000;
PRAGMA journal_mode=WAL;
PRAGMA quick_check;
```

Migracje są wersjonowane w `SchemaVersions`. Przed migracją istniejącej bazy powstaje spójny backup wykonany przez `SqliteConnection.BackupDatabase`.

## Tabele

### TaskRuns

Główny rekord zadania. Zawiera status, cel, workspace, aktywny plan, aktywną sesję, ostatni checkpoint, snapshot ustawień i wersję rekordu.

### Plans i PlanSteps

Plan jest wersjonowany. Replan lub przejście do kolejnego segmentu tworzy nowy rekord `Plans`, a poprzedni otrzymuje status `Superseded`.

Od schematu v2 każda wersja może reprezentować segment planowania kroczącego i przechowuje:

```text
SegmentNumber
IsFinalSegment
SegmentGoal
NextPlanningHint
ProgressSnapshotJson
Fingerprint
```

Indeks `IX_Plans_Task_Segment` umożliwia szybkie odtworzenie całej historii segmentów tasku.

Kroki mają rosnącą sekwencję i status:

```text
Pending, Ready, Running, Completed, Failed, Blocked, Skipped, Cancelled
```

Po ukończeniu kroku następny `Pending` przechodzi atomowo do `Ready`.

### AgentSessions

Jedno zadanie może mieć wiele logicznych sesji. Sesje tworzone są dla:

```text
NewTask
ApplicationRestart
ContextRollover
PlanSegment
ManualResume
ErrorRecovery
```

Nowa sesja rollover/recovery wskazuje poprzednią przez `ParentSessionId`.

### Messages

Przechowuje historię zwykłego chatu i pracy agenta. Sekwencja rośnie w obrębie tasku. Pełna historia pozostaje w bazie nawet wtedy, gdy część wiadomości nie trafia do kolejnego promptu.

### Turns

Tabela przygotowana do korelacji tur LLM z krokiem i sesją.

### ToolCalls

Rejestruje pełny cykl narzędzia:

```text
Pending
AwaitingPermission
Dispatched
Completed
Failed
Denied
Cancelled
UnknownAfterRestart
```

Zapisywane są pełny wynik, wersja do kontekstu, czas trwania, właściwości read-only/idempotent i błąd.

### Checkpoints

Checkpoint zawiera:

- task, sesję, plan i krok,
- rodzaj,
- JSON stanu,
- licznik tokenów,
- ostatni tool call,
- SHA-256 JSON-u stanu.

Rodzaje obejmują między innymi:

```text
PlanningCompleted
BeforeToolCall
AfterToolCall
StepCompleted
SessionRollover
PlanSegmentCompleted
PlanSegmentPlanned
FinalGoalAudit
TaskCompleted
Failure
Recovery
```

### RollingSummaries

Podsumowania są wersjonowane. Rekord wskazuje zakres sekwencji wiadomości, JSON podsumowania i koszt tokenowy.

### SemanticMemories

Pamięć ma zakres `Task`, `Workspace` albo `Global`.

Klucz deduplikacji:

```text
Scope + WorkspaceKey + MemoryKey
```

- `Task`: `WorkspaceKey` jest identyfikatorem tasku,
- `Workspace`: `WorkspaceKey` jest znormalizowaną ścieżką,
- `Global`: `WorkspaceKey` jest NULL.

Wyszukiwanie UI używa SQL `LIKE`; nie jest to wyszukiwanie wektorowe.

### Events, SettingsSnapshots, McpServerSnapshots

- `Events` — strukturalne zdarzenia runtime,
- `SettingsSnapshots` — ustawienia związane historycznie z taskiem,
- `McpServerSnapshots` — rzeczywisty snapshot każdego włączonego serwera MCP i jego katalogu narzędzi, zapisywany dla sesji początkowej, rolloverowej i recovery.

## Transakcje krytyczne

W jednej transakcji wykonywane są między innymi:

- utworzenie tasku, planu, kroków i pierwszej sesji,
- ukończenie kroku i aktywacja następnego,
- replan i zmiana aktywnego planu,
- checkpoint i aktualizacja `LastCheckpointId`,
- rollover sesji,
- utworzenie sesji recovery.

## Lokalizacja

Domyślnie:

```text
data\llama-agent.db
data\backups\
```

Ścieżki względne są rozwiązywane względem katalogu pliku wykonywalnego.