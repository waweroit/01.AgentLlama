# Status implementacji

Data: 2026-07-18

## Fazy

| Faza | Status | Zakres |
|---|---|---|
| 0 — analiza referencji | Ukończona | Audyt AgentAI i llama.cpp, `reference-audit.md`, brak zmian w llama.cpp. |
| 1 — solution i UI | Ukończona | Projekty src/test, DI, WinForms, statusy usług, UI logger. |
| 2 — SQLite i modele | Ukończona | Schemat v2, WAL/FK, backup, integralność, store tasków/planu/sesji/checkpointów i segmentów. |
| 3 — zwykły chat | Ukończona i zweryfikowana live | SSE, anulowanie, historia SQLite, nowa sesja, completion i streaming z `qwen3-coder-30b`. |
| 4 — MCP | Ukończona i zweryfikowana live | Agregacja wielu serwerów, niezależne sesje, JSON/SSE, uprawnienia, stabilne nazwy, dispatcher, backoff i snapshoty. |
| 5 — plan i agent loop | Ukończona | Plan JSON, repair, walidacja, wykonywanie kroków, evidence gate, checkpointy i replan. |
| 5A — planowanie kroczące | Ukończona i zweryfikowana live | Rolling Horizon, Progress Snapshot, wersjonowane segmenty, anti-loop, final audit, rollover na granicy segmentu. |
| 6 — budżet i summary | Ukończona | Dokładne liczenie, fallback, progi, kompresja, strukturalny summary. |
| 7 — rollover | Ukończona | Continuation packet, wersjonowany summary, nowa sesja przy presji kontekstu oraz granicy segmentu. |
| 8 — restart i recovery | Ukończona i zweryfikowana E2E | Trwała pętla automatycznego recovery bez ręcznego Resume, backoff, świeża sesja, retry kroku, replan, startup recovery także dla Blocked/Failed oraz bezpieczna pauza przy nieznanym skutku zapisu. |
| 9 — pamięć semantyczna | Ukończona | Task/Workspace/Global, deduplikacja, LIKE, edycja, pin, deactivate, delete. |
| 10 — test i Release | Ukończona | Build Release, testy offline, testy live llama.cpp/MCP/rolling task i smoke test UI. |

## Konfiguracja zweryfikowana live

```text
llama.cpp: http://127.0.0.1:8081/v1
model:     qwen3-coder-30b
MCP:       http://127.0.0.1:5056/mcp
```

## Planowanie kroczące

Domyślna konfiguracja nowych tasków:

```text
PlanningMode:                         RollingHorizon
RollingHorizonMaxSteps:               10
RollingHorizonMaxSegments:            30
RollingHorizonRepeatedSegmentLimit:   10
RolloverOnPlanSegment:                True
FinalGoalAuditEnabled:                True
```

Mechanizm:

- tworzy tylko najbliższy segment planu,
- używa 1–3 kroków dla prostych etapów i maksymalnie 5 dla większych,
- zapisuje każdą wersję planu jako osobny segment,
- buduje Progress Snapshot ze wszystkimi krokami, evidence i tool callami,
- zapisuje udane, nieudane i nierozstrzygnięte wyniki MCP,
- blokuje użycie nieudanego `tool-...` jako dowodu końcowego sukcesu,
- wykonuje końcowy audit celu przed `Completed`,
- generuje kolejny segment, gdy audit wykryje otwarte wymagania,
- wykrywa powtarzające się segmenty przez fingerprint i podobieństwo Jaccarda,
- traktuje limity i podobne segmenty jako progi zmiany strategii; przy włączonym automatic recovery task nie wymaga ręcznego Resume,
- opcjonalnie wykonuje session rollover z powodem `PlanSegment`,
- zachowuje kompatybilność: stare snapshoty bez `PlanningMode` działają jako `FullPlan`.

Szczegóły: `rolling-horizon-planning.md`.

## Autonomiczne recovery

Domyślna konfiguracja Release:

```text
AutomaticRecoveryEnabled:               True
AutomaticRecoveryInitialDelaySeconds:      1
AutomaticRecoveryMaxDelaySeconds:          30
AutomaticRecoveryReplanAfterAttempts:       3
AutoResume:                              True
ResumeRequiresConfirmation:             False
```

Runtime utrzymuje task w pracy do `Completed`, `Cancelled` albo świadomego `Paused`. Wyjątki techniczne, błędy struktury odpowiedzi, niepoprawne decyzje, timeouty i osiągnięcie limitów próby przechodzą przez `Recovering`. Recovery zapisuje checkpoint, tworzy sesję `ErrorRecovery`, ponawia aktualny krok, a po kolejnych niepowodzeniach zastępuje aktywny plan inną strategią. Backoff ogranicza szybkie pętle, ale nie stanowi limitu liczby prób.

Po restarcie automatycznie podejmowane są taski `Running`, `Recovering`, `Blocked` i `Failed`. Ręczna decyzja pozostaje konieczna tylko po `Pause`, odmowie uprawnienia albo gdy wynik wcześniejszej operacji zapisującej jest nieznany i nie można jej bezpiecznie powtórzyć.

## MCP

Adapter:

- tworzy osobne połączenie i sesję dla każdego włączonego serwera,
- agreguje katalogi do wspólnej listy,
- używa nazw `serverName__toolName`,
- wykrywa kolizje nazw po normalizacji,
- utrzymuje globalny `SemaphoreSlim`,
- stosuje exponential backoff z ustawieniami per serwer,
- nie ponawia automatycznie narzędzia zapisującego po niepewnym błędzie,
- zapisuje snapshot każdego serwera do `McpServerSnapshots` dla nowej, rolloverowej i recovery sesji,
- klasyfikuje strukturalne wyniki `success=false`, `timedOut=true`, `matched=false`, niezerowy `exitCode` i `errorCode` jako nieudane.

## SQLite v2

Migracja v1 → v2:

- tworzy automatyczny backup istniejącej bazy,
- dodaje do `Plans`: `SegmentNumber`, `IsFinalSegment`, `SegmentGoal`, `NextPlanningHint`, `ProgressSnapshotJson`, `Fingerprint`,
- tworzy indeks `IX_Plans_Task_Segment`,
- przechodzi `PRAGMA quick_check`,
- zachowuje wszystkie wcześniejsze taski i plany.

## UI

Zakładka `Plan` pokazuje:

- numer segmentu,
- wersję planu,
- cel segmentu,
- informację `Finalny: Tak/Nie`.

Pole `Task result` agreguje wszystkie segmenty i ich kroki, także po ponownym uruchomieniu aplikacji.

Zakładka `Configuration → Settings → Agent` udostępnia cały tryb Rolling Horizon.

## Weryfikacja automatyczna

Zestaw standardowy:

```text
Core.Tests:            21
Infrastructure.Tests:   7
EndToEnd.Tests:        29
LiveEndToEnd.Tests:     3 (neutralne bez zmiennej środowiskowej)
Razem:                 60
Błędy:                  0
```

Testy Rolling Horizon obejmują:

- przejście z segmentu 1 do segmentu 2,
- zapis pełnej historii planów,
- rollover sesji na granicy segmentu,
- końcowy audit i checkpoint,
- blokadę powtarzającego się segmentu,
- fingerprint i detekcję podobieństwa,
- Progress Snapshot z tool callami,
- migrację bazy v1 → v2 wraz z backupem.

Jawny zestaw live:

```bat
set LLAMA_AGENT_RUN_LIVE_TESTS=1
dotnet test tests\LlamaAgent.LiveEndToEnd.Tests\LlamaAgent.LiveEndToEnd.Tests.csproj -c Release --no-build
```

Wynik live:

```text
LlamaCpp health/completion/streaming: PASS
MCP multi-server aggregation/tool call: PASS
Real RollingHorizon agent task + MCP evidence + FinalGoalAudit: PASS
Passed: 3/3
```

Realny test agentowy:

- model wygenerował jeden finalny segment kroczący,
- agent wywołał `live__server_info`,
- wynik MCP został zapisany jako evidence,
- krok został ukończony,
- runtime wykonał Final Goal Audit,
- plan zapisał numer segmentu, cel, flagę finalną i fingerprint,
- task osiągnął `Completed`.
