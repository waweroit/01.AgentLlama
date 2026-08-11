# LlamaAgent

`llama-agent.exe` to aplikacja C# / .NET 10 / WinForms uruchamiająca jednego trwałego agenta dla lokalnego `llama-server` i jednego lub wielu serwerów MCP.

## Zaimplementowane

- rozdzielona solution z warstwami Core, Application, WinForms i adapterami infrastruktury,
- zwykły chat z historią SQLite, streamingiem SSE, anulowaniem i przyciskiem tworzenia nowej pustej sesji,
- trwałe taski, wersjonowane plany i kroki,
- planowanie kroczące `RollingHorizon`: segmenty 1–5 kroków, Progress Snapshot, automatyczny kolejny segment i końcowy audit celu,
- wersjonowana historia wszystkich segmentów planu, anti-loop oraz limit maksymalnej liczby segmentów,
- opcjonalny rollover sesji LLM na granicy segmentu,
- sekwencyjna pętla jednego agenta,
- natywne tool calle OpenAI przekazywane do MCP,
- agregacja wszystkich włączonych serwerów MCP,
- osobna sesja i katalog narzędzi dla każdego serwera MCP,
- stabilne nazwy narzędzi `serverName__toolName`,
- globalnie maksymalnie jeden request MCP naraz,
- exponential backoff z widocznym harmonogramem reconnectu w logach,
- bezpieczne ponowienia tylko dla operacji katalogowych oraz narzędzi read-only/idempotent,
- snapshot katalogu każdego serwera MCP zapisany dla każdej sesji agenta,
- checkpoint przed i po narzędziu oraz po ukończonym kroku,
- WAL, foreign keys, migracje, backup i kontrola integralności SQLite,
- budżet kontekstu i dokładne liczenie tokenów przez llama.cpp,
- kompresja kontekstu przy 72% i 84%,
- atomowy rollover sesji przy 90%/96%,
- autonomiczne recovery podczas pracy: błędy modelu, walidacji, planu, kontekstu i przejściowe błędy infrastruktury nie wymagają ręcznego `Resume`,
- recovery po restarcie obejmujące także historyczne taski `Blocked` i `Failed`, które są automatycznie podejmowane,
- eskalacja recovery: świeża sesja, backoff, ponowienie kroku i wymuszony replan po kolejnych niepowodzeniach,
- odbudowa znanych identyfikatorów evidence z SQLite po wznowieniu kroku,
- odrzucanie błędnej referencji evidence z prośbą o korektę zamiast natychmiastowego kończenia tasku,
- zakaz automatycznego ponawiania zapisującego tool calla o nieznanym skutku,
- pamięć semantyczna Task/Workspace/Global bez RAG i embeddingów: trwałe memory candidates, filtrowanie zakresów, ponowne wstrzykiwanie do kroków w ograniczonym budżecie tokenowym oraz edycja w zakładce Memory,
- deterministyczna polityka procesów interaktywnych: programy z `ReadKey`/`ReadLine`, UI, serwery, watchery i REPL są kierowane do `StartProcess`, a timeout lub samozadeklarowany test nie stanowi dowodu wysłania inputu,
- log tekstowy, JSONL i zakładka Logs z filtrami poziomu, kategorii i `TaskRunId`,
- pauza widoku, auto-scroll, kopiowanie wybranych wpisów i otwieranie katalogu logów,
- edytowalne ustawienia i prompty,
- opcjonalne uruchamianie procesu `llama-server.exe`,
- single-instance mutex,
- testy jednostkowe, integracyjne, end-to-end i live end-to-end.

## Wymagania

- Windows 10/11,
- .NET Desktop Runtime 10 do uruchomienia builda framework-dependent,
- .NET SDK 10 do kompilacji,
- `llama-server` udostępniający API OpenAI,
- co najmniej jeden serwer MCP Streamable HTTP.

Domyślna konfiguracja:

```text
llama-server: http://127.0.0.1:8081/v1
model:        qwen3-coder-30b
MCP:          http://127.0.0.1:5056/mcp
```

## Build i testy

```bat
dotnet restore LlamaAgent.sln
dotnet build LlamaAgent.sln -c Release
dotnet test LlamaAgent.sln -c Release --no-build
```

Testy live są domyślnie neutralne i uruchamiają realne requesty dopiero po ustawieniu zmiennej:

```bat
set LLAMA_AGENT_RUN_LIVE_TESTS=1
dotnet test tests\LlamaAgent.LiveEndToEnd.Tests\LlamaAgent.LiveEndToEnd.Tests.csproj -c Release --no-build
```

Testy live sprawdzają:

- health, completion i streaming realnego `llama-server`,
- agregację dwóch logicznych serwerów MCP,
- realne wywołanie `server_info`,
- pełny jednowątkowy task agenta w trybie `RollingHorizon`, zakończony na podstawie evidence MCP,
- finalny segment, końcowy audit celu oraz zapis metadanych segmentu,
- zapis `McpServerSnapshots` dla sesji.

Plik wykonywalny:

```text
src\LlamaAgent.WinForms\bin\Release\net10.0-windows\llama-agent.exe
```

## Uruchomienie

```bat
dotnet run --project src\LlamaAgent.WinForms\LlamaAgent.WinForms.csproj -c Release
```

albo bezpośrednio:

```bat
src\LlamaAgent.WinForms\bin\Release\net10.0-windows\llama-agent.exe
```

## Planowanie kroczące

Domyślny tryb dla nowych tasków:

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

W trybie `RollingHorizon` planner tworzy tylko najbliższy segment. Po ukończeniu wszystkich jego kroków runtime:

1. zapisuje `Progress Snapshot` z historią kroków, evidence oraz udanymi i nieudanymi tool callami,
2. wykonuje końcowy audit, gdy segment jest oznaczony jako finalny,
3. kończy task wyłącznie po pozytywnym audicie bez otwartych problemów,
4. w przeciwnym razie generuje kolejny segment,
5. wykrywa powtarzające się segmenty i uruchamia recovery z nową strategią zamiast wymagać ręcznego `Resume`,
6. opcjonalnie rozpoczyna świeżą sesję LLM na granicy segmentu.

`FullPlan` zachowuje wcześniejsze zachowanie jednego kompletnego planu. Stare snapshoty konfiguracji bez pola `PlanningMode` są interpretowane jako `FullPlan`, dzięki czemu wznowienie wcześniejszych tasków nie zmienia ich semantyki.

Szczegóły: `docs/rolling-horizon-planning.md`.

## Autonomiczne recovery

Przy domyślnej konfiguracji użytkownik uruchamia task jeden raz. Runtime kontynuuje pracę aż do `Completed`, `Cancel/Stop` albo świadomego `Pause`.

```json
{
  "AutomaticRecoveryEnabled": true,
  "AutomaticRecoveryInitialDelaySeconds": 1,
  "AutomaticRecoveryMaxDelaySeconds": 30,
  "AutomaticRecoveryReplanAfterAttempts": 3
}
```

Błędy odpowiedzi LLM, niepoprawny `revise_plan`, błędne evidence, timeouty, wyczerpanie tur, problemy kontekstu i przejściowe awarie LLM/MCP powodują przejście `Running → Recovering → Running`. Recovery zapisuje checkpoint, tworzy świeżą sesję, najpierw ponawia bieżący krok, a po kolejnych niepowodzeniach generuje nową strategię lub plan.

Ręczne `Resume` pozostaje wyłącznie funkcją administracyjną dla tasków ręcznie zapauzowanych. Odmowa uprawnienia MCP oraz nieznany skutek operacji zapisującej po restarcie ustawiają `Paused`, ponieważ dalsze działanie wymaga świadomej decyzji użytkownika.

## Pamięć semantyczna

Ukończony krok może zapisać 0–3 trwałe rekordy `memoryCandidates`. Pamięć jest rozdzielona na zakresy `Task`, `Workspace` i `Global`, deduplikowana stabilnym `memoryKey` i prezentowana w zakładce `Memory` wraz z workspace, taskiem, tagami, ważnością, confidence oraz źródłem.

Przed kolejnym krokiem runtime ładuje aktywne wpisy właściwe dla bieżącego tasku i workspace, rankinguje je względem celu/kroku i wstrzykuje jako blok `SEMANTIC MEMORY` w limicie `Context.SemanticMemoryTokenBudget`. Pamięć nie jest traktowana jako evidence wykonania.

Szczegóły: `docs/semantic-memory.md`.

## Procesy interaktywne

Wybór narzędzia uruchomieniowego zależy od semantyki programu:

```text
program kończy się samodzielnie
→ narzędzie run-and-wait

ReadKey / ReadLine / UI / serwer / watcher / REPL
→ StartProcess
```

Runtime odrzuca blokujące `RunDotNetProject` i `RunExecutableWithOutputExpectation`, gdy wymaganie wskazuje program oczekujący na input. Jeżeli zadanie wymaga rzeczywistego wysłania klawisza lub tekstu, ukończenie wymaga evidence z dedykowanego narzędzia wejściowego procesu. Sam timeout, `StartProcess` albo `record_runtime_test_result` nie potwierdzają interakcji. Gdy katalog MCP nie zawiera capability do przekazania inputu, task przechodzi do `Paused` z konkretnym powodem zamiast zapętlać recovery lub fałszywie kończyć się sukcesem.

## Konfiguracja MCP

W `Mcp.Servers` można umieścić wiele włączonych serwerów:

```json
{
  "Name": "local",
  "BaseUrl": "http://127.0.0.1:5056/mcp",
  "Enabled": true,
  "RequestTimeoutSeconds": 120,
  "ReconnectMaxAttempts": 5,
  "ReconnectInitialDelayMilliseconds": 500,
  "ReconnectMaxDelayMilliseconds": 15000
}
```

Nazwy serwerów muszą pozostać unikalne po normalizacji do znaków alfanumerycznych i `_`.

## Uprawnienia MCP

- narzędzia read-only są wykonywane bez dialogu,
- narzędzie zapisujące wymaga decyzji użytkownika,
- `Yes` — zezwolenie dla tego narzędzia w bieżącym tasku,
- `No` — jednorazowe zezwolenie,
- `Cancel` — odmowa, status `Paused` i oczekiwanie na świadomą decyzję użytkownika.

## Dane

Domyślnie obok pliku wykonywalnego:

```text
data\llama-agent.db
data\backups\
data\logs\llama-agent-YYYYMMDD.log
data\logs\llama-agent-YYYYMMDD.jsonl
```

Repozytorium `C:\Users\wawer\Desktop\LocalLLMProject\llama.cpp` pozostaje niezmodyfikowane.
