# Architektura LlamaAgent

## Cel

`llama-agent.exe` jest hostem WinForms dla jednego trwałego agenta współpracującego z:

- lokalnym `llama-server` przez API zgodne z OpenAI,
- wszystkimi włączonymi serwerami MCP z listy skonfigurowanej w pliku ustawień,
- bazą SQLite przechowującą stan zadania, plan, sesje, wiadomości, narzędzia, checkpointy, podsumowania i pamięć semantyczną.

Repozytorium `llama.cpp` nie jest modyfikowane.

## Solution

```text
LlamaAgent.WinForms
  -> LlamaAgent.Application
  -> Infrastructure.Llm
  -> Infrastructure.Mcp
  -> Infrastructure.Sqlite
  -> Infrastructure.Logging

LlamaAgent.Application
  -> LlamaAgent.Core

Infrastructure.*
  -> LlamaAgent.Core
```

### LlamaAgent.Core

Zawiera:

- encje domenowe i statusy,
- kontrakty portów infrastruktury,
- kontrakty pętli agenta i MCP,
- kalkulator budżetu kontekstu,
- modele pamięci semantycznej,
- politykę uprawnień narzędzi.

Nie zależy od WinForms, SQLite, HTTP ani konkretnego modelu.

### LlamaAgent.Application

Zawiera use case'y i orkiestrację:

- start, pause, resume i cancel tasku,
- generowanie oraz walidację planu,
- planowanie kroczące: segmenty, Progress Snapshot, anti-loop i Final Goal Audit,
- generowanie kolejnego segmentu na podstawie trwałej historii wykonania,
- sekwencyjną, trwałą pętlę wykonawczą działającą do ukończenia albo ingerencji użytkownika,
- automatyczne recovery podczas pracy: backoff, checkpoint, świeża sesja, retry kroku i replan,
- recovery po restarcie także dla technicznych stanów `Blocked` i `Failed`,
- zarządzanie kontekstem i rolloverem,
- zwykły chat,
- ładowanie i zapis konfiguracji,
- katalog edytowalnych promptów.

### LlamaAgent.Infrastructure.Llm

`LlamaServerClient` implementuje:

- health check z fallbackiem,
- pobieranie `/props`,
- dokładne liczenie tokenów przez `chat/completions/input_tokens`,
- streaming SSE zwykłego chatu,
- natywne `tool_calls` dla pętli agenta,
- kontrolowany fallback, gdy serwer odrzuca `response_format`,
- pojedynczą bramkę `SemaphoreSlim` dla requestów.

`LlamaServerProcessManager` opcjonalnie uruchamia `llama-server.exe` i przekazuje stdout/stderr do logów.

### LlamaAgent.Infrastructure.Mcp

`McpServerClient` jest agregatorem wszystkich włączonych serwerów. Każdy serwer ma własny `HttpClient`, identyfikator sesji, handshake i katalog, natomiast agregator ma globalną bramkę jednego requestu MCP.

Każde połączenie implementuje:

```text
initialize
notifications/initialized
tools/list
tools/call
```

Transport przyjmuje `application/json` oraz `text/event-stream`. Narzędzia otrzymują stabilne nazwy:

```text
serverName__toolName
```

Reconnect używa konfigurowalnego exponential backoff. Log zawiera numer następnej próby, opóźnienie i czas planowanego połączenia. Operacje katalogowe oraz narzędzia read-only/idempotent mogą być bezpiecznie ponawiane; narzędzia zapisujące nie są ponawiane automatycznie po niepewnym błędzie.

Pełny wynik pozostaje w SQLite, a wersja ograniczona trafia do kontekstu modelu. Dla każdej sesji agenta zapisywany jest snapshot wszystkich serwerów i ich katalogów w `McpServerSnapshots`.

### LlamaAgent.Infrastructure.Sqlite

Zawiera:

- migrator i kontrolę integralności,
- store zwykłego chatu,
- atomowy store tasków i planów,
- zapis tool calli i checkpointów,
- rollover i recovery sesji,
- wyszukiwanie oraz edycję pamięci semantycznej.

### LlamaAgent.Infrastructure.Logging

Loguje równolegle do:

```text
data\logs\llama-agent-YYYYMMDD.log
data\logs\llama-agent-YYYYMMDD.jsonl
```

Zdarzenia logu są publikowane do UI bez uzależniania loggera od WinForms.

### LlamaAgent.WinForms

Host zawiera wyłącznie prezentację i składanie zależności:

- zakładki Chat, Task, Plan, Logs, Memory i Configuration,
- listę trwałych tasków,
- kontrolki Start/Pause/Resume/Stop,
- pasek stanu usług i kontekstu,
- dialog uprawnień dla narzędzi zapisujących,
- edytor ustawień i promptów.

## Rolling Horizon

W trybie `RollingHorizon` każda wersja `Plan` jest segmentem. Gdy aktywny segment nie ma już kroków do wykonania, `TaskExecutionCoordinator`:

1. odczytuje całą historię planów i tool calli,
2. buduje `RollingProgressSnapshot`,
3. wykonuje `FinalGoalAudit`, jeżeli segment był oznaczony jako finalny,
4. kończy task tylko przy pozytywnym audicie bez otwartych problemów,
5. w przeciwnym razie generuje kolejny segment,
6. sprawdza fingerprint segmentu i limity anti-loop,
7. opcjonalnie wywołuje `RolloverSessionAsync(..., "PlanSegment", ...)`.

Planer nie jest wykonywany jako sztuczny krok planu. Granica segmentu jest kontrolowana przez runtime i posiada własne checkpointy.

## Trwała pętla recovery

`RunTaskOwnedAsync` jest nadrzędną pętlą autonomiczną. Nie kończy się po technicznym `Blocked` lub `Failed`; takie stany są mapowane na `Recovering`, po czym runtime:

1. zapisuje przyczynę i checkpoint,
2. stosuje exponential backoff,
3. reaktywuje bieżący krok i czyści techniczny stan terminalny,
4. tworzy sesję `ErrorRecovery` z continuation packet,
5. ponawia krok w świeżym kontekście,
6. po kolejnych niepowodzeniach generuje zastępczy segment lub pełny plan,
7. wraca do `Running`.

Liczba prób recovery nie ma twardego limitu. Limity tur, błędnych decyzji, prób kroku i podobnych segmentów są progami eskalacji strategii. Pętla zatrzymuje się tylko dla `Completed`, `Cancelled` albo `Paused` wynikającego z działania użytkownika lub niepewnego skutku operacji zapisującej.

Po starcie aplikacji automatycznie podejmowane są taski `Running`, `Recovering`, `Blocked` i `Failed`. Status `Resume` pozostaje funkcją ręcznego wznowienia tasku zapauzowanego, a nie elementem normalnego wykonywania.

## Gwarancje współbieżności

Runtime wymusza:

1. jednego aktywnego agenta przez globalny `SemaphoreSlim`,
2. jedno wywołanie LLM przez bramkę klienta HTTP,
3. jedno wywołanie MCP przez bramkę klienta MCP,
4. jedną instancję aplikacji przez systemowy mutex.

## Decyzje sterujące

Model zwraca jedno z:

```text
continue
complete_step
revise_plan
blocked
complete_task
fail_task
```

`complete_step` wymaga:

- `successCriteriaMet=true`,
- niepustego `stepResult`,
- referencji do znanego tool calla albo jawnego markera `no-tool:*`.

`complete_task` nie omija pozostałych kroków planu.

## Pamięć bez RAG

Pamięć semantyczna przechowuje krótkie fakty, decyzje, ograniczenia, preferencje, środowisko, artefakty, lekcje, otwarte problemy i wzorce błędów. Rekord powstaje wyłącznie jako zweryfikowany `memoryCandidate` zwrócony przy ukończeniu kroku.

Przed wykonaniem kroku runtime ładuje aktywne rekordy z zakresów:

- `Global`,
- `Workspace` zgodnego z bieżącą ścieżką,
- `Task` zgodnego z bieżącym taskiem.

Wpisy są rankingowane tekstowo według celu i aktualnego kroku oraz ograniczane przez `SemanticMemoryTokenBudget`. Trafiają do promptu jako osobny blok `SEMANTIC MEMORY`. Nie są traktowane jako evidence wykonania i nie mogą zastąpić aktualnej obserwacji przez MCP.

Nie występują:

- embeddingi,
- baza wektorowa,
- cosine similarity,
- chunkowanie dokumentów,
- dokumentowy RAG.

Szczegóły: `semantic-memory.md`.
