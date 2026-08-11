# Plan implementacji `llama-agent.exe`

**Docelowy katalog projektu**

```text
C:\Users\wawer\Desktop\LocalLLMProject\llama-agent
```

**Projekt referencyjny UI**

```text
C:\Users\wawer\Desktop\LocalLLMProject\AgentAI
```

**Silnik LLM**

```text
C:\Users\wawer\Desktop\LocalLLMProject\llama.cpp
```

## 1. Ustalenia bazowe

1. Aplikacja będzie osobnym programem Windows: `llama-agent.exe`.
2. Język i platforma: C# / .NET 10 / WinForms.
3. `llama.cpp` pozostaje silnikiem inferencji i serwerem API. Nie należy wciskać logiki agenta do `server.cpp`.
4. `llama-agent.exe` komunikuje się z `llama-server` przez API zgodne z OpenAI.
5. Narzędzia wykonawcze są pobierane z serwerów MCP. Runtime agenta nie zawiera domenowych narzędzi wykonawczych.
6. W jednej chwili działa:
   - maksymalnie jedno wywołanie LLM,
   - maksymalnie jedno narzędzie,
   - jeden aktywny agent.
7. Stan zadania, plan, kroki, sesje, wiadomości, checkpointy, podsumowania i pamięć semantyczna są zapisywane w SQLite.
8. Nie implementujemy:
   - RAG dokumentowego,
   - wektorowej bazy danych,
   - embeddingów,
   - wyszukiwania podobieństwa,
   - chunkowania dokumentów,
   - równoległych subagentów.
9. Pamięć długotrwała ma postać ustrukturyzowanych faktów i decyzji. Nie jest to RAG.
10. Po zbliżeniu się do limitu kontekstu runtime zamyka bieżącą sesję logiczną, tworzy pakiet kontynuacyjny i automatycznie rozpoczyna nową sesję w tym samym miejscu zadania.

---

## 2. Cel produktu

`llama-agent.exe` ma łączyć cztery funkcje:

1. **Chat**
   - zwykła rozmowa z lokalnym modelem,
   - streaming odpowiedzi,
   - historia rozmów,
   - widoczne wywołania narzędzi.

2. **Wykonywanie zadania**
   - przyjęcie celu użytkownika,
   - utworzenie trwałego planu,
   - wykonywanie kolejnych kroków,
   - kontrola statusu i możliwość zatrzymania.

3. **Trwałość i odzyskiwanie**
   - checkpointy,
   - wznowienie po zamknięciu lub awarii programu,
   - brak utraty planu i wykonanych kroków,
   - bezpieczna obsługa niedokończonych tool calli.

4. **Zarządzanie kontekstem**
   - dokładny budżet tokenów,
   - rolling summary,
   - kompresja wyników narzędzi,
   - automatyczny rollover do nowej sesji.

---

## 3. Architektura wysokiego poziomu

```text
+-------------------------------------------------------------+
| LlamaAgent.WinForms                                         |
| MainForm, chat, plan, task control, logs, memory, settings  |
+-----------------------------+-------------------------------+
                              |
                              v
+-------------------------------------------------------------+
| LlamaAgent.Application                                      |
| Use cases, commands, queries, UI orchestration              |
+-----------------------------+-------------------------------+
                              |
                              v
+-------------------------------------------------------------+
| LlamaAgent.Core                                             |
| Agent loop, task state machine, plan, context, recovery     |
+-------------+----------------------+------------------------+
              |                      |
              v                      v
+---------------------------+  +------------------------------+
| Infrastructure.Llm        |  | Infrastructure.Mcp           |
| llama-server OpenAI API   |  | HTTP/SSE MCP client          |
+---------------------------+  +------------------------------+
              |                      |
              +-----------+----------+
                          v
+-------------------------------------------------------------+
| Infrastructure.Sqlite / Infrastructure.Logging              |
| SQLite, migrations, repositories, file/UI logs              |
+-------------------------------------------------------------+
```

WinForms jest wyłącznie hostem i warstwą prezentacji. Logika agenta, SQLite, MCP, klient LLM i zarządzanie kontekstem muszą znajdować się w osobnych bibliotekach.

---

## 4. Proponowana struktura solution

```text
llama-agent/
├─ LlamaAgent.sln
├─ Directory.Build.props
├─ README.md
├─ docs/
│  ├─ architecture.md
│  ├─ database.md
│  ├─ context-rollover.md
│  └─ recovery.md
├─ src/
│  ├─ LlamaAgent.WinForms/
│  ├─ LlamaAgent.Application/
│  ├─ LlamaAgent.Core/
│  ├─ LlamaAgent.Infrastructure.Llm/
│  ├─ LlamaAgent.Infrastructure.Mcp/
│  ├─ LlamaAgent.Infrastructure.Sqlite/
│  └─ LlamaAgent.Infrastructure.Logging/
├─ tests/
│  ├─ LlamaAgent.Core.Tests/
│  ├─ LlamaAgent.Infrastructure.Tests/
│  └─ LlamaAgent.EndToEnd.Tests/
└─ data/
   ├─ llama-agent.db
   ├─ logs/
   └─ backups/
```

### Odpowiedzialność projektów

#### `LlamaAgent.WinForms`

- `Program.cs`
- `MainForm`
- kontrolki rozmowy,
- edytor zadania,
- widok planu,
- konsola logów,
- ustawienia,
- obsługa przycisków Start/Pause/Resume/Stop.

Nie zawiera logiki wykonawczej.

#### `LlamaAgent.Application`

- use case `StartTask`,
- `ResumeTask`,
- `PauseTask`,
- `CancelTask`,
- `SendChatMessage`,
- `UpdateSettings`,
- mapowanie modeli domenowych na modele UI,
- event bus dla odświeżania interfejsu.

#### `LlamaAgent.Core`

- modele domenowe,
- stan zadania,
- trwały plan,
- agent loop,
- polityka kontekstu,
- rolling summary,
- rollover sesji,
- recovery policy,
- pamięć semantyczna,
- interfejsy portów infrastruktury.

#### `LlamaAgent.Infrastructure.Llm`

- klient `llama-server`,
- streaming SSE,
- łączenie fragmentów tool call,
- pobieranie informacji o modelu,
- tokenizacja i liczenie tokenów,
- obsługa błędów limitu kontekstu.

#### `LlamaAgent.Infrastructure.Mcp`

- MCP Streamable HTTP jako transport podstawowy,
- opcjonalna obsługa SSE zgodnie z możliwościami serwera,
- `initialize`,
- `tools/list`,
- `tools/call`,
- reconnect i backoff,
- mapowanie definicji MCP na format narzędzi OpenAI.

#### `LlamaAgent.Infrastructure.Sqlite`

- połączenie SQLite,
- migracje,
- transakcje,
- repozytoria,
- WAL,
- indeksy,
- integralność danych.

#### `LlamaAgent.Infrastructure.Logging`

- log plikowy,
- sink do UI,
- korelacja zdarzeń,
- redakcja danych wrażliwych,
- rotacja logów.

---

## 5. Główne encje domenowe

### 5.1 `TaskRun`

Reprezentuje całe zadanie użytkownika.

```text
Id
Title
OriginalGoal
NormalizedGoal
WorkspacePath
Status
CreatedAt
StartedAt
FinishedAt
ActivePlanId
ActiveSessionId
LastCheckpointId
SettingsSnapshotId
FailureReason
RowVersion
```

Statusy:

```text
Draft
Planning
Running
Paused
Blocked
Completed
Failed
Cancelled
Recovering
```

### 5.2 `Plan`

```text
Id
TaskRunId
Version
Goal
Status
CreatedAt
SupersededAt
ReasonForRevision
```

Plan jest wersjonowany. Replan nie nadpisuje poprzedniego planu.

### 5.3 `PlanStep`

```text
Id
PlanId
Sequence
Title
Objective
SuccessCriteriaJson
Status
AssignedRole
AttemptCount
StartedAt
FinishedAt
LastError
ResultSummary
EvidenceJson
```

Statusy:

```text
Pending
Ready
Running
Completed
Failed
Blocked
Skipped
Cancelled
```

W pierwszej wersji `AssignedRole` ma zawsze wartość `Agent`. Pole pozostaje, aby model danych nie wymagał przebudowy, ale nie uruchamiamy subagentów.

### 5.4 `AgentSession`

Logiczna sesja modelu. Jedno zadanie może mieć wiele sesji po rolloverze.

```text
Id
TaskRunId
ParentSessionId
Sequence
Status
StartReason
EndReason
StartedAt
FinishedAt
InitialContextTokens
FinalContextTokens
RollingSummaryId
ContinuationPacketJson
```

Przyczyny rozpoczęcia:

```text
NewTask
ApplicationRestart
ContextRollover
ManualResume
ErrorRecovery
```

### 5.5 `Message`

```text
Id
TaskRunId
SessionId
Sequence
Role
Content
ReasoningSummary
ToolCallsJson
TokenCount
CreatedAt
IsIncludedInCurrentContext
```

Role:

```text
System
User
Assistant
Tool
Internal
```

Nie zapisujemy ani nie prezentujemy ukrytego chain-of-thought. `ReasoningSummary` oznacza wyłącznie krótkie, użytkowe uzasadnienie decyzji, które model jawnie zwrócił.

### 5.6 `ToolCall`

```text
Id
TaskRunId
SessionId
StepId
TurnId
ExternalCallId
ServerId
ToolName
ArgumentsJson
Status
IsReadOnly
IsIdempotent
RequestedAt
DispatchedAt
CompletedAt
ResultText
ResultForContext
ErrorText
DurationMs
```

Statusy:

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

### 5.7 `Checkpoint`

```text
Id
TaskRunId
SessionId
PlanId
StepId
Sequence
Kind
CreatedAt
StateJson
RollingSummaryId
LastMessageSequence
LastToolCallId
ContextTokenCount
Checksum
```

Rodzaje:

```text
TaskStarted
PlanningCompleted
BeforeToolCall
AfterToolCall
StepCompleted
SessionRollover
TaskPaused
TaskCompleted
Failure
ApplicationShutdown
Recovery
```

Wymagany checkpoint powstaje po każdym ukończonym kroku. Dodatkowo tworzymy mikro-checkpointy przed i po tool callu, ponieważ samo zapisywanie po kroku nie wystarcza do bezpiecznego odzyskiwania po awarii.

### 5.8 `RollingSummary`

```text
Id
TaskRunId
SessionId
Version
CoversMessageFrom
CoversMessageTo
SummaryJson
TokenCount
CreatedAt
```

### 5.9 `SemanticMemory`

To nie jest RAG ani magazyn dokumentów. Jest to zbiór krótkich, znaczeniowych rekordów wyprowadzonych z pracy agenta.

```text
Id
Scope
WorkspaceKey
TaskRunId
Category
MemoryKey
Content
TagsJson
Importance
Confidence
SourceType
SourceId
CreatedAt
UpdatedAt
ExpiresAt
IsPinned
IsActive
```

Zakres:

```text
Global
Workspace
Task
```

Kategorie:

```text
Fact
Decision
Constraint
UserPreference
Environment
Artifact
Lesson
FailurePattern
OpenIssue
```

---

## 6. Schemat SQLite

Minimalny zestaw tabel:

```text
SchemaVersions
TaskRuns
Plans
PlanSteps
AgentSessions
Messages
Turns
ToolCalls
Checkpoints
RollingSummaries
SemanticMemories
Events
SettingsSnapshots
McpServerSnapshots
```

### Zasady bazy

1. `PRAGMA journal_mode=WAL`.
2. `PRAGMA foreign_keys=ON`.
3. Każda zmiana stanu zadania odbywa się w transakcji.
4. Zapis wiadomości, tool calla, zdarzenia i aktualizacji checkpointu musi być atomowy tam, gdzie tworzą jeden logiczny etap.
5. Każde zadanie posiada rosnący `Sequence`.
6. Migracje są wykonywane przed uruchomieniem UI.
7. Przy starcie baza przechodzi szybkie sprawdzenie integralności.
8. Przed migracją tworzona jest kopia w `data\backups`.
9. W pierwszej wersji użyć `Microsoft.Data.Sqlite`, bez pełnego ORM. Jawny SQL ułatwi kontrolę transakcji i schematu recovery.

---

## 7. Stan i pętla agenta

### 7.1 Przebieg główny

```text
Start lub Resume
    |
    v
Wczytaj TaskRun + aktywny Plan + ostatni Checkpoint
    |
    v
Wybierz aktualny krok
    |
    v
Zbuduj ContextPacket
    |
    v
Sprawdź budżet tokenów
    |
    +--> rollover, gdy kontekst jest zbyt pełny
    |
    v
Wywołaj llama-server
    |
    +--> model zwrócił tool call
    |       |
    |       v
    |   zapisz tool call
    |       |
    |       v
    |   sprawdź uprawnienia
    |       |
    |       v
    |   wykonaj jedno narzędzie MCP
    |       |
    |       v
    |   zapisz pełny wynik i wersję skompresowaną
    |       |
    |       v
    |   checkpoint
    |       |
    |       +--------------------> następna tura
    |
    +--> model zwrócił decyzję sterującą
            |
            +--> continue
            +--> complete_step
            +--> revise_plan
            +--> blocked
            +--> complete_task
```

### 7.2 Protokół decyzji sterującej

MCP pozostaje jedynym źródłem narzędzi wykonawczych. Sterowanie runtime nie jest narzędziem MCP.

Gdy model nie zwraca tool calla, musi zwrócić zwalidowaną strukturę:

```json
{
  "decision": "complete_step",
  "message": "Projekt został zbudowany bez błędów.",
  "stepResult": {
    "summary": "Build Release zakończony kodem 0.",
    "successCriteriaMet": true,
    "evidenceRefs": ["tool-call-id"]
  },
  "planRevision": null,
  "memoryCandidates": []
}
```

Dozwolone decyzje:

```text
continue
complete_step
revise_plan
blocked
complete_task
fail_task
```

Parser:

1. waliduje JSON,
2. waliduje status względem aktualnego stanu,
3. sprawdza referencje evidence,
4. przy błędzie wykonuje jedną próbę naprawy formatu,
5. po drugim błędzie zapisuje zdarzenie i zatrzymuje zadanie jako `Blocked`.

Preferowany jest `response_format`/JSON schema, gdy model i `llama-server` poprawnie go obsługują. Adapter LLM musi mieć fallback do jawnego bloku JSON.

### 7.3 Kryteria zakończenia kroku

Krok nie może zostać zakończony tylko dlatego, że model napisał „gotowe”.

Wymagane:

- spełnione kryteria sukcesu,
- referencje do wyników narzędzi albo jawne uzasadnienie, że krok nie wymaga narzędzia,
- brak nierozwiązanego błędu tool calla,
- poprawna tranzycja stanu.

---

## 8. Zarządzanie budżetem kontekstu

### 8.1 Źródło limitu

Kolejność ustalania limitu:

1. wartość wykryta z `llama-server`,
2. wartość skonfigurowana dla modelu,
3. bezpieczna wartość domyślna.

Runtime nie zakłada, że zadeklarowane okno modelu jest równe uruchomionemu `--ctx-size`.

### 8.2 Dokładne liczenie tokenów

Preferowana kolejność:

1. endpoint tokenizacji udostępniany przez `llama-server`,
2. lokalny adapter zgodny z modelem, jeśli będzie potrzebny,
3. konserwatywny estymator znakowy wyłącznie jako fallback.

Tokeny muszą być liczone dla:

- system promptu,
- planu,
- wiadomości,
- rolling summary,
- pamięci semantycznej,
- definicji narzędzi MCP,
- wyników narzędzi,
- narzutu formatu chat template.

### 8.3 Wzór

```text
MaxInputTokens =
    ContextSize
  - ReservedOutputTokens
  - SafetyMarginTokens
```

Następnie:

```text
CurrentInputTokens =
    SystemPrompt
  + GoalAndPlan
  + ToolDefinitions
  + RollingSummary
  + SemanticMemoryPack
  + RecentMessages
  + RecentToolResults
  + ChatTemplateOverhead
```

### 8.4 Progi

Wartości konfigurowalne:

```text
SoftCompressionThreshold = 0.72
HardCompressionThreshold = 0.84
SessionRolloverThreshold  = 0.90
EmergencyThreshold        = 0.96
```

Znaczenie:

- `72%`: ograniczenie liczby starych wiadomości,
- `84%`: wymuszenie aktualizacji rolling summary i mocniejsza kompresja wyników narzędzi,
- `90%`: zakończenie sesji i rollover przed następnym wywołaniem,
- `96%`: awaryjny rollover bez dalszej próby dodawania danych.

Progi liczymy względem `MaxInputTokens`, nie pełnego `ContextSize`.

### 8.5 Priorytet danych w kontekście

Od najwyższego:

1. system prompt i zasady bezpieczeństwa,
2. główny cel,
3. aktualny krok i kryteria sukcesu,
4. stan planu,
5. ostatni checkpoint,
6. rolling summary,
7. ostatnie błędy i nierozwiązane problemy,
8. ostatnie wyniki narzędzi,
9. ostatnie wiadomości,
10. pamięć semantyczna,
11. starsza rozmowa.

Pełne logi i pełne wyniki narzędzi pozostają w SQLite, ale nie są automatycznie ponownie wkładane do promptu.

---

## 9. Rolling summary

### 9.1 Format

Podsumowanie ma być strukturalne:

```json
{
  "goal": "",
  "currentState": "",
  "completedSteps": [],
  "currentStep": {
    "id": "",
    "objective": "",
    "progress": "",
    "successCriteria": []
  },
  "nextAction": "",
  "decisions": [],
  "constraints": [],
  "modifiedFiles": [],
  "createdArtifacts": [],
  "importantPaths": [],
  "toolOutcomes": [],
  "knownErrors": [],
  "failedApproaches": [],
  "openIssues": [],
  "userInstructions": [],
  "environmentFacts": []
}
```

### 9.2 Zasady aktualizacji

1. Podsumowanie jest aktualizowane inkrementalnie.
2. Model otrzymuje:
   - poprzednie podsumowanie,
   - tylko wiadomości jeszcze nieobjęte podsumowaniem.
3. Stara wersja nie jest nadpisywana; tworzymy nowy rekord z numerem wersji.
4. Podsumowanie musi zachować:
   - dokładne ścieżki,
   - nazwy projektów i plików,
   - kody błędów,
   - wykonane komendy,
   - decyzje,
   - aktualny krok,
   - następne działanie.
5. Nie należy przechowywać prywatnego chain-of-thought.
6. Podsumowanie musi przejść walidację JSON.
7. Po nieudanej walidacji używana jest ostatnia poprawna wersja, a task nie może utracić stanu.

---

## 10. Rollover sesji

### 10.1 Warunek

Rollover jest wykonywany przed kolejnym wywołaniem LLM, gdy prognozowany prompt przekroczy `SessionRolloverThreshold`.

Dodatkowo rollover uruchamia się po błędzie API wskazującym przekroczenie kontekstu.

### 10.2 Sekwencja atomowa

```text
1. Zatrzymaj tworzenie kolejnej tury.
2. Dokończ zapis już otrzymanych danych.
3. Zaktualizuj rolling summary.
4. Utwórz ContinuationPacket.
5. Utwórz checkpoint SessionRollover.
6. Zamknij starą AgentSession.
7. Utwórz nową AgentSession z ParentSessionId.
8. Zapisz system prompt nowej sesji.
9. Wstaw ContinuationPacket jako stan startowy.
10. Kontynuuj ten sam PlanStep.
```

Punkty 4-8 powinny być zapisane w jednej transakcji.

### 10.3 `ContinuationPacket`

```json
{
  "taskRunId": "",
  "goal": "",
  "planVersion": 1,
  "planStatus": "",
  "completedStepIds": [],
  "currentStep": {},
  "rollingSummary": {},
  "semanticMemory": [],
  "lastToolCalls": [],
  "pendingOrUnknownToolCalls": [],
  "nextAction": "",
  "constraints": [],
  "sessionSequence": 2,
  "previousSessionId": ""
}
```

Nowa sesja nie odtwarza całej starej rozmowy. Dostaje:

- system prompt,
- cel,
- aktualny plan,
- `ContinuationPacket`,
- kilka ostatnich wiadomości potrzebnych do zachowania lokalnej ciągłości.

### 10.4 Zachowanie po błędzie limitu

1. Rozpoznać błąd kontekstu.
2. Nie powtarzać identycznego requestu.
3. Wykonać emergency rolling summary.
4. Utworzyć nową sesję.
5. Ponowić turę jeden raz.
6. Jeśli błąd się powtórzy, przejść do `Blocked` i pokazać szczegóły w UI.

---

## 11. Wznowienie po restarcie

### 11.1 Start aplikacji

```text
Start programu
    |
    v
Migracje i kontrola bazy
    |
    v
Wykrycie TaskRun w stanie Running/Recovering
    |
    v
Kontrola dostępności llama-server
    |
    v
Kontrola serwerów MCP
    |
    v
Odtworzenie ostatniego checkpointu
    |
    v
Analiza niedokończonych tool calli
    |
    v
Automatyczne lub ręczne Resume
```

### 11.2 Tryby

```text
AutoResume = true
ResumeRequiresConfirmation = false
```

Oba ustawienia są konfigurowalne. Domyślnie agent ma kontynuować automatycznie po przywróceniu usług, ale UI musi wyraźnie pokazać proces recovery.

### 11.3 Niedokończony tool call

Najważniejszy przypadek:

```text
Status = Dispatched
brak CompletedAt
brak pełnego wyniku
```

Po restarcie status zmienia się na:

```text
UnknownAfterRestart
```

Zasady:

- read-only i idempotentne narzędzie może zostać automatycznie ponowione,
- narzędzie zapisujące nie może zostać ślepo ponowione,
- agent otrzymuje informację, że wynik jest nieznany,
- najpierw powinien sprawdzić stan skutku innym narzędziem,
- jeśli nie można zweryfikować skutku, task przechodzi do `Blocked` albo prosi użytkownika o decyzję.

To zapobiega podwójnemu zapisowi, podwójnemu wysłaniu lub ponownemu uruchomieniu operacji destrukcyjnej.

### 11.4 Single instance

Aplikacja powinna używać systemowego mutexu. Druga instancja nie może jednocześnie wykonywać tego samego zadania ani zapisywać do tej samej bazy.

---

## 12. Semantyczna pamięć długotrwała bez RAG

### 12.1 Znaczenie

„Semantyczna” oznacza, że przechowujemy sens i ustalenia, a nie pełne surowe transkrypcje.

Przykłady:

```text
Constraint:
Tester nie może modyfikować plików źródłowych.

Environment:
llama-server działa pod http://127.0.0.1:8080/v1.

Decision:
Do komunikacji MCP używany jest Streamable HTTP.

FailurePattern:
Po tool callu X należy sprawdzić kod wyjścia, nie tylko tekst odpowiedzi.

Artifact:
Projekt docelowy znajduje się w C:\Temp\CpuTemperatureReader.
```

### 12.2 Brak RAG

Nie występują:

- embeddingi,
- wektory,
- cosine similarity,
- chunking dokumentów,
- baza wektorowa,
- semantyczne wyszukiwanie dokumentów.

### 12.3 Dobór pamięci do nowej sesji

Pamięć jest wybierana deterministycznie:

1. rekordy `Task`,
2. rekordy `Workspace`,
3. przypięte rekordy `Global`,
4. dopasowane kategorie,
5. jawne tagi,
6. ważność,
7. aktualność.

Każdy rekord ma stabilny `MemoryKey`, np.:

```text
workspace.llama-agent.build-command
workspace.llama-agent.mcp.transport
task.123.current-blocker
user.agent.parallelism
```

Duplikaty są łączone po `Scope + WorkspaceKey + MemoryKey`.

### 12.4 Tworzenie pamięci

Kandydaci powstają:

- po zakończeniu kroku,
- po błędzie zakończonym diagnozą,
- przy rolloverze,
- przy zakończeniu zadania.

Runtime waliduje kandydatów i ogranicza ich liczbę. Nie każda wiadomość staje się pamięcią.

### 12.5 Zarządzanie w UI

Zakładka `Memory`:

- filtr zakresu,
- filtr kategorii,
- wyszukiwanie tekstowe SQL `LIKE`/FTS,
- przypinanie,
- edycja,
- dezaktywacja,
- usuwanie,
- pokazanie źródła i zadania.

SQLite FTS może zostać użyte do zwykłego wyszukiwania tekstowego. Nie jest to wyszukiwanie wektorowe ani RAG.

---

## 13. Integracja z `llama-server`

### 13.1 Funkcje klienta

```text
HealthCheckAsync
ListModelsAsync
GetServerPropertiesAsync
CountTokensAsync
StreamChatCompletionAsync
CancelCompletionAsync
```

### 13.2 Streaming

Klient musi:

- czytać SSE fragment po fragmencie,
- oddzielnie składać `content`,
- oddzielnie składać argumenty tool call,
- zachować `tool_call_id`,
- obsłużyć wiele fragmentów jednego wywołania,
- zapisywać częściową odpowiedź w UI,
- dopiero po zakończeniu strumienia uznać tool call za kompletny.

### 13.3 Błędy

Klasyfikacja:

```text
TransientNetwork
ServerUnavailable
ModelUnavailable
ContextOverflow
InvalidToolCall
InvalidStructuredResponse
Cancelled
PermanentApiError
```

Retry stosujemy tylko dla błędów przejściowych i z limitem.

### 13.4 Zarządzanie procesem

Konfiguracja może zawierać:

```text
ManageLlamaServerProcess
LlamaServerExecutablePath
LlamaServerArguments
LlamaServerWorkingDirectory
StartupTimeoutSeconds
ShutdownWithAgent
```

Tryby:

1. połączenie z już uruchomionym serwerem,
2. uruchomienie `llama-server.exe` przez `llama-agent.exe`.

Wyjście procesu `stdout/stderr` jest widoczne w logach z kategorią `LLAMA-SERVER`.

---

## 14. Integracja MCP

### 14.1 Transport

Podstawowy:

```text
Streamable HTTP
```

Nagłówki klienta muszą akceptować co najmniej:

```text
application/json
text/event-stream
```

### 14.2 Cykl połączenia

```text
connect
initialize
initialized notification
tools/list
index tools
health state = Ready
```

### 14.3 Wywołanie

```text
Agent request
 -> permission policy
 -> one-at-a-time dispatcher
 -> tools/call
 -> persist full result
 -> generate ResultForContext
 -> append tool message
```

### 14.4 Reconnect

- exponential backoff,
- limit prób,
- widoczny status w UI,
- brak utraty aktywnego tasku,
- po ponownym połączeniu ponowne `tools/list`,
- snapshot definicji narzędzi przypisany do sesji.

### 14.5 Konflikty nazw

Narzędzia z wielu serwerów otrzymują stabilną nazwę:

```text
serverName__toolName
```

Nazwa i mapowanie są przechowywane w `McpServerSnapshots`.

### 14.6 Uprawnienia

Polityki:

```text
AskEveryTime
AllowOnce
AllowForTask
AllowForServer
Deny
```

Operacje read-only mogą mieć osobną politykę od operacji zapisujących.

---

## 15. Interfejs WinForms wzorowany na `AgentAI`

Przed implementacją należy wykonać inwentaryzację projektu `AgentAI`:

- układ `MainForm`,
- sposób logowania do kontrolki UI,
- klasy ustawień,
- sposób prezentacji chatu,
- kontrolę uruchamiania zadania,
- sposób synchronizacji wątków z UI,
- nazewnictwo i styl kontrolek.

Nie należy kopiować całej logiki projektu. Reużywamy wzorzec obsługi i ergonomię, natomiast runtime agenta pozostaje osobnym modułem.

### 15.1 Układ główny

```text
+--------------------------------------------------------------+
| Menu / status llama-server / status MCP / aktywny model      |
+---------------+----------------------------------------------+
| Tasks/Chats   | Chat | Task | Plan | Logs | Memory | Config |
|               |                                              |
|               | aktywny widok                                |
|               |                                              |
+---------------+----------------------------------------------+
| status tasku | krok | sesja | tokeny | Start/Pause/Stop      |
+--------------------------------------------------------------+
```

### 15.2 Zakładka `Chat`

- historia wiadomości,
- role użytkownik/assistant/tool/system,
- streaming tekstu,
- osobne karty tool call,
- możliwość zatrzymania generowania,
- pole wpisywania wiadomości,
- przełącznik `Chat` / `Task`.

### 15.3 Zakładka `Task`

- nazwa zadania,
- pełny cel,
- workspace,
- Start,
- Pause,
- Resume,
- Stop,
- status,
- bieżący krok,
- następna akcja,
- przyczyna blokady.

### 15.4 Zakładka `Plan`

`DataGridView`:

```text
No.
Status
Title
Objective
Attempt
Started
Finished
Result
```

Dodatkowo:

- wersja planu,
- historia replanów,
- szczegóły kryteriów sukcesu,
- ręczne zatrzymanie przed następnym krokiem.

### 15.5 Zakładka `Logs`

- log na żywo,
- filtr poziomu,
- filtr kategorii,
- filtr `TaskRunId`,
- czyszczenie widoku bez kasowania pliku,
- otwarcie katalogu logów,
- kopiowanie wybranych wpisów.

### 15.6 Zakładka `Memory`

- lista pamięci,
- zakres,
- kategoria,
- ważność,
- źródło,
- przypięcie,
- edycja/usunięcie.

### 15.7 Zakładka `Configuration`

Sekcje:

```text
LLM
MCP
Agent
Context
Storage
Logging
Prompts
```

### 15.8 Pasek kontekstu

Widoczny cały czas:

```text
Current: 21 350
Maximum input: 43 500
Usage: 49%
Session: 2
Rollover at: 90%
```

Kolor i komunikat ostrzegawczy zmieniają się przy kolejnych progach.

---

## 16. Logowanie

### 16.1 Kategorie

```text
HOST
UI
AGENT
PLAN
STEP
LLM
MCP
TOOL
CONTEXT
SUMMARY
MEMORY
DATABASE
RECOVERY
LLAMA-SERVER
```

### 16.2 Korelacja

Każdy wpis może zawierać:

```text
TaskRunId
SessionId
TurnId
StepId
ToolCallId
```

### 16.3 Format

Log tekstowy dla użytkownika i strukturalny JSONL dla diagnostyki:

```text
data\logs\llama-agent-YYYYMMDD.log
data\logs\llama-agent-YYYYMMDD.jsonl
```

### 16.4 Zasady

1. Logi UI nie mogą blokować wątku wykonawczego.
2. Aktualizacja WinForms przez `SynchronizationContext`/`BeginInvoke`.
3. Pełne requesty i odpowiedzi LLM są opcjonalne.
4. Sekrety, nagłówki autoryzacyjne i klucze API są maskowane.
5. Operacje zapisu i odczytu pamięci są logowane.
6. Każdy rollover i recovery ma osobny, czytelny blok logu.
7. Log powinien pokazywać, dlaczego element został usunięty z kontekstu.

---

## 17. Konfiguracja

Przykład:

```json
{
  "Llm": {
    "BaseUrl": "http://127.0.0.1:8080/v1",
    "Model": "qwen3.5-9b",
    "ApiKey": "",
    "Temperature": 0.2,
    "TopP": 0.8,
    "MaxOutputTokens": 4096,
    "RequestTimeoutSeconds": 600,
    "ManageProcess": false,
    "ExecutablePath": "",
    "Arguments": ""
  },
  "Agent": {
    "MaxTurnsPerStep": 50,
    "MaxStepAttempts": 10,
    "ParallelLlmCalls": 1,
    "ParallelToolCalls": 1,
    "AutoResume": true,
    "ResumeRequiresConfirmation": false,
    "CheckpointBeforeToolCall": true,
    "CheckpointAfterToolCall": true
  },
  "Context": {
    "ContextSizeOverride": 0,
    "ReservedOutputTokens": 4096,
    "SafetyMarginTokens": 1024,
    "SoftCompressionThreshold": 0.72,
    "HardCompressionThreshold": 0.84,
    "SessionRolloverThreshold": 0.90,
    "EmergencyThreshold": 0.96,
    "RecentMessageLimit": 12,
    "RecentToolResultLimit": 6,
    "SemanticMemoryTokenBudget": 1500
  },
  "Storage": {
    "DatabasePath": "data\\llama-agent.db",
    "BackupDirectory": "data\\backups",
    "EnableWal": true
  },
  "Mcp": {
    "Servers": []
  },
  "Logging": {
    "MinimumLevel": "Information",
    "LogDirectory": "data\\logs",
    "LogRawLlmTraffic": false,
    "LogRawMcpTraffic": false
  }
}
```

Ustawienia używane przez rozpoczęte zadanie są zapisywane jako `SettingsSnapshot`. Zmiana globalnej konfiguracji nie powinna zmieniać historycznego znaczenia starego tasku.

---

## 18. Prompty

Pliki:

```text
prompts\agent-system.txt
prompts\planner.txt
prompts\step-executor.txt
prompts\rolling-summary.txt
prompts\memory-extractor.txt
prompts\recovery.txt
prompts\structured-response-repair.txt
```

Mimo że logicznie występują funkcje planowania, wykonywania i podsumowania, działa jeden agent i jedna kolejka LLM. Są to różne tryby promptu, nie równoległe subagenty.

Prompty powinny być edytowalne w zakładce `Configuration`, z możliwością przywrócenia wartości domyślnych.

---

## 19. Kolejność implementacji

### Faza 0 — analiza referencji i baseline

1. Odczytać strukturę `AgentAI`.
2. Zidentyfikować:
   - główny formularz,
   - logger UI,
   - klienta LLM,
   - klasy settings,
   - sposób zapisu rozmów,
   - sposób uruchamiania zadania.
3. Odczytać istotne elementy aktualnego `llama.cpp`:
   - API chatu,
   - tool call,
   - MCP w UI jako referencję protokołu,
   - endpoint tokenizacji i właściwości modelu.
4. Zapisać `docs\reference-audit.md`.
5. Nie wprowadzać zmian w repozytorium `llama.cpp`.

**Kryterium zakończenia:** udokumentowane elementy, które adaptujemy, i elementy, których nie kopiujemy.

### Faza 1 — solution i szkielet UI

1. Utworzyć `LlamaAgent.sln`.
2. Utworzyć projekty z rozdziału 4.
3. Dodać DI i konfigurację.
4. Utworzyć `MainForm` z docelowym układem zakładek.
5. Dodać UI logger.
6. Dodać statusy `llama-server`, MCP i SQLite.

**Kryterium:** aplikacja Release uruchamia się jako `llama-agent.exe`, pokazuje UI i zapisuje log startowy.

### Faza 2 — SQLite i modele domenowe

1. Utworzyć encje.
2. Utworzyć migracje.
3. Włączyć WAL i FK.
4. Utworzyć repozytoria.
5. Dodać transakcje i checkpoint store.
6. Dodać testy migracji i integralności.

**Kryterium:** można utworzyć task, plan, kroki, sesję i odtworzyć je po ponownym uruchomieniu.

### Faza 3 — zwykły chat z `llama-server`

1. Health check.
2. Lista modeli.
3. Streaming odpowiedzi.
4. Historia wiadomości w SQLite.
5. Anulowanie generowania.
6. Liczenie tokenów.
7. Obsługa błędów.

**Kryterium:** zwykła rozmowa działa stabilnie bez MCP i bez agent loop.

### Faza 4 — MCP

1. Konfiguracja serwerów.
2. Połączenie HTTP.
3. `initialize`.
4. `tools/list`.
5. wyświetlenie narzędzi,
6. `tools/call`,
7. uprawnienia,
8. reconnect,
9. sekwencyjny dispatcher.

**Kryterium:** model może wywołać pojedyncze narzędzie, wynik jest zapisany i wraca do kolejnej tury.

### Faza 5 — trwały plan i agent loop

1. Generowanie planu w JSON.
2. Walidacja planu.
3. Zapis `Plan` i `PlanStep`.
4. Uruchomienie aktualnego kroku.
5. Protokół decyzji sterującej.
6. Zakończenie kroku na podstawie kryteriów.
7. Replan jako nowa wersja.
8. checkpoint po kroku.

**Kryterium:** zadanie wielokrokowe jest wykonywane sekwencyjnie i cały plan jest widoczny w UI.

### Faza 6 — rolling summary i budżet kontekstu

1. Token budget service.
2. priorytety kontekstu,
3. kompresja wyników narzędzi,
4. rolling summary,
5. wersjonowanie podsumowań,
6. pasek tokenów w UI.

**Kryterium:** aplikacja zawsze zna prognozowany rozmiar kolejnego promptu i nie wysyła requestu przekraczającego limit.

### Faza 7 — rollover sesji

1. `ContinuationPacket`.
2. zamknięcie starej sesji,
3. utworzenie nowej,
4. kontynuacja tego samego kroku,
5. obsługa emergency rollover,
6. UI historii sesji.

**Kryterium:** test z celowo małym limitem kontekstu tworzy co najmniej dwie sesje, a zadanie kończy się bez utraty stanu.

### Faza 8 — restart i recovery

1. wykrywanie aktywnych tasków,
2. odtworzenie checkpointu,
3. recovery tool calli,
4. auto-resume,
5. mutex,
6. symulacja awarii.

**Kryterium:** przerwanie procesu podczas zadania i ponowne uruchomienie kontynuuje zadanie od ostatniego bezpiecznego miejsca.

### Faza 9 — pamięć semantyczna

1. extractor kandydatów,
2. walidacja i deduplikacja,
3. zakres Task/Workspace/Global,
4. budowa `SemanticMemoryPack`,
5. zakładka Memory,
6. logowanie odczytów i zapisów.

**Kryterium:** ważne ustalenie z poprzedniej sesji jest dostępne po rolloverze i restarcie bez wczytywania całej historii.

### Faza 10 — test końcowy i Release

1. testy jednostkowe,
2. testy integracyjne,
3. testy end-to-end,
4. test długiego zadania,
5. test rolloveru,
6. test awarii,
7. test rozłączenia MCP,
8. test niedostępnego `llama-server`,
9. build Release,
10. instrukcja uruchomienia.

**Kryterium:** powstaje działający plik:

```text
src\LlamaAgent.WinForms\bin\Release\net10.0-windows\llama-agent.exe
```

---

## 20. Testy obowiązkowe

### Jednostkowe

- poprawne tranzycje `TaskRun`,
- poprawne tranzycje `PlanStep`,
- odrzucenie niepoprawnego `complete_step`,
- merge rolling summary,
- deduplikacja pamięci,
- obliczanie budżetu,
- wybór wiadomości do kontekstu,
- tworzenie `ContinuationPacket`,
- recovery tool calla.

### Integracyjne

- migracje SQLite,
- transakcja checkpointu,
- zapis i odczyt pełnej historii,
- klient SSE,
- składanie fragmentów tool call,
- MCP initialize/list/call,
- reconnect MCP.

### End-to-end

1. Zwykły chat.
2. Zadanie bez narzędzia.
3. Zadanie z jednym narzędziem.
4. Zadanie z wieloma krokami.
5. Tool call zakończony błędem.
6. Model zwraca błędny JSON.
7. Rollover wymuszony małym kontekstem.
8. Restart po zakończeniu kroku.
9. Restart w trakcie read-only tool calla.
10. Restart w trakcie narzędzia zapisującego.
11. Utrata połączenia z MCP.
12. Utrata połączenia z LLM.
13. Replan po nieudanej strategii.
14. Kontynuacja zadania przez trzy sesje.

---

## 21. Najważniejsze scenariusze akceptacyjne

### Scenariusz A — rollover bez utraty miejsca

1. Agent wykonuje krok 4 z 8.
2. Kontekst osiąga próg 90%.
3. Stara sesja jest zamknięta.
4. Powstaje rolling summary i checkpoint.
5. Nowa sesja zaczyna się od kroku 4.
6. Agent nie powtarza ukończonych kroków 1-3.
7. Po ukończeniu kroku 4 przechodzi do kroku 5.

### Scenariusz B — restart aplikacji

1. Task ma status `Running`.
2. Aplikacja zostaje zakończona.
3. Po uruchomieniu wykrywa task.
4. Wczytuje ostatni checkpoint.
5. Sprawdza LLM i MCP.
6. Tworzy sesję `ApplicationRestart`.
7. Kontynuuje aktualny krok.

### Scenariusz C — nieznany wynik narzędzia

1. Tool call został wysłany.
2. Proces kończy się przed zapisem wyniku.
3. Po restarcie call ma status `UnknownAfterRestart`.
4. Narzędzie zapisujące nie jest automatycznie powtarzane.
5. Agent najpierw sprawdza stan skutku.
6. Dopiero po weryfikacji kontynuuje.

### Scenariusz D — pamięć bez RAG

1. Agent zapisuje decyzję o komendzie build.
2. Rozmowa przechodzi rollover.
3. Nowa sesja otrzymuje odpowiedni rekord pamięci Workspace.
4. Nie są generowane embeddingi.
5. Nie jest przeszukiwana baza wektorowa.
6. Pełna stara rozmowa nie trafia do kontekstu.

---

## 22. Poza zakresem pierwszej wersji

- RAG dokumentowy,
- embeddingi,
- wektorowa baza danych,
- indeksowanie całego repozytorium,
- automatyczne przeszukiwanie internetu,
- wiele agentów działających równolegle,
- równoległe tool calle,
- praca jako usługa Windows,
- zdalny panel webowy,
- bezpośrednia modyfikacja kodu `llama.cpp`,
- synchronizacja pamięci przez sieć.

---

## 23. Definition of Done

Projekt jest ukończony dopiero wtedy, gdy:

1. `llama-agent.exe` buduje się w Release bez błędów.
2. UI zawiera Chat, Task, Plan, Logs, Memory i Configuration.
3. Chat z `llama-server` działa strumieniowo.
4. MCP łączy się przez HTTP i udostępnia narzędzia.
5. Agent wykonuje narzędzia pojedynczo.
6. Plan i kroki są osobnymi encjami SQLite.
7. Każdy ukończony krok posiada checkpoint.
8. Program potrafi wznowić zadanie po restarcie.
9. Rolling summary jest wersjonowane.
10. Budżet kontekstu jest liczony przed requestem.
11. Rollover tworzy nową sesję i kontynuuje ten sam krok.
12. Pamięć semantyczna działa bez embeddingów i bazy wektorowej.
13. Niedokończone narzędzie zapisujące nie jest ślepo powtarzane.
14. Wszystkie istotne działania są widoczne w logu UI i pliku.
15. Test end-to-end potwierdza kontynuację zadania przez kilka sesji.
16. Repozytorium `llama.cpp` pozostaje niezmodyfikowane.

---

## 24. Pierwszy krok implementacyjny po akceptacji planu

Rozpocząć wyłącznie od Fazy 0:

1. szczegółowo przeanalizować `AgentAI`,
2. szczegółowo przeanalizować lokalną wersję `llama.cpp`,
3. utworzyć `docs\reference-audit.md`,
4. utworzyć solution i pusty szkielet projektów,
5. wykonać pierwszy build Release.

Dopiero po poprawnym szkielecie należy implementować SQLite i runtime. Nie należy zaczynać od UI połączonego z całą logiką w `MainForm`.
