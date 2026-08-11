# Audyt referencji — AgentAI i llama.cpp

Data audytu: 2026-07-17

## Zakres

Przeanalizowano lokalne repozytoria:

- `C:\Users\wawer\Desktop\LocalLLMProject\AgentAI`
- `C:\Users\wawer\Desktop\LocalLLMProject\llama.cpp`

Repozytorium `llama.cpp` pozostaje tylko referencją i nie jest modyfikowane.

## AgentAI — elementy adaptowane

### Host WinForms

- `src\Host.WinForms\Program.cs` używa standardowego wejścia `[STAThread]` i `ApplicationConfiguration.Initialize()`.
- `src\Host.WinForms\MainForm.cs` składa widoki jako osobne kontrolki i deleguje zachowanie do presenterów.
- Inicjalizacja runtime odbywa się po pokazaniu formularza, dzięki czemu błędy startowe mogą zostać pokazane w UI.
- Zamknięcie formularza jawnie zwalnia presentery i runtime.

Do `LlamaAgent` adaptujemy:

- programatyczne składanie głównego formularza,
- osobne widoki/zakładki,
- cienki host WinForms,
- inicjalizację asynchroniczną po `Shown`,
- aktualizowanie UI przez `BeginInvoke`/kontekst UI,
- czytelne statusy usług.

### Konfiguracja

`AgentAI.Host.WinForms.AppSettings` rozdziela ustawienia llama.cpp, MCP, ścieżek, trwałości, logowania i limitów. Przydatne są również domyślne wartości:

- llama.cpp: `http://127.0.0.1:8080/v1`,
- MCP: `http://127.0.0.1:5055/mcp`,
- pojedyncze wywołanie LLM i MCP,
- jawne limity kontekstu i timeouty.

Do `LlamaAgent` adaptujemy strukturę sekcji, ale nie wieloagentowe profile.

### Klient llama.cpp

`AgentAI.Infrastructure.LlamaCpp.Client.LlamaCppChatClient` potwierdza działający wzorzec:

- OpenAI-compatible `chat/completions`,
- SSE przez `HttpCompletionOption.ResponseHeadersRead`,
- obsługa `data: ...` i `[DONE]`,
- natywne `tools` i `tool_calls`,
- bramka `SemaphoreSlim` wymuszająca pojedynczy request,
- nagłówki `Accept: application/json` i `text/event-stream`,
- `id_slot` i `cache_prompt` jako rozszerzenia llama.cpp.

Do nowego projektu przenosimy sam wzorzec protokołu, nie kod domenowy AgentAI.

### Klient MCP

`AgentAI.Infrastructure.Mcp.Transport.HttpMcpTransport` potwierdza:

- Streamable HTTP przez POST,
- `Accept: application/json` oraz `text/event-stream`,
- `MCP-Protocol-Version: 2025-06-18`,
- obsługę `Mcp-Session-Id`,
- osobną bramkę pojedynczego wywołania,
- timeout per request.

Do `LlamaAgent` adaptujemy transport i cykl `initialize -> initialized -> tools/list`; nie adaptujemy selektora narzędzi pisanego pod role wielu agentów.

## AgentAI — elementy niekopiowane

- wieloagentowy workflow Planner/Executor/Verifier/Presenter/ToolAgent,
- równoległe lub przełączane role agentów,
- domenowe selektory narzędzi i profile per-agent,
- istniejący schemat danych i mechanizm runów,
- stare prompty wieloagentowe,
- heurystyki specyficzne dla wcześniejszych scenariuszy,
- logika wykonawcza umieszczona w hostach.

Nowy runtime ma jednego aktywnego agenta i jedną kolejkę LLM/tool.

## llama.cpp — potwierdzone endpointy lokalnej wersji

W `tools\server\server.cpp` zarejestrowane są między innymi:

- `GET /health` i `GET /v1/health`,
- `GET /props`,
- `GET /models` i `GET /v1/models`,
- `POST /chat/completions` i `POST /v1/chat/completions`,
- `POST /tokenize`,
- `POST /apply-template`,
- `POST /chat/completions/input_tokens`,
- `POST /v1/chat/completions/input_tokens`,
- `GET /slots` i `POST /slots/:id_slot`.

Wnioski:

1. Health check powinien preferować `/health`, z fallbackiem do `/v1/models`.
2. Dokładny budżet promptu powinien preferować `/v1/chat/completions/input_tokens`, ponieważ uwzględnia chat template i tools.
3. `/tokenize` pozostaje fallbackiem dla surowego tekstu.
4. `/props` może służyć do wykrywania właściwości uruchomionego serwera i kontekstu.
5. Streaming i tool calls mogą korzystać z OpenAI-compatible `/v1/chat/completions`.
6. Nie należy modyfikować `server.cpp`; cała orkiestracja pozostaje w `llama-agent.exe`.

## Decyzje architektoniczne po audycie

- `LlamaAgent.WinForms` jest wyłącznie hostem i prezentacją.
- Porty infrastruktury znajdują się w `LlamaAgent.Core`.
- Use cases i orkiestracja UI znajdują się w `LlamaAgent.Application`.
- Klienci llama.cpp i MCP są oddzielnymi adapterami.
- SQLite używa `Microsoft.Data.Sqlite` i jawnego SQL.
- Logowanie ma dwa wyjścia: tekstowe i JSONL oraz zdarzenie do UI.
- Jedno wywołanie LLM i jedno wywołanie MCP są wymuszane oddzielnymi `SemaphoreSlim`.
- Pierwszy szkielet nie zawiera RAG, embeddingów ani subagentów.

## Ryzyka wykryte

- Strumień SSE może zawierać pofragmentowane argumenty tool call; parser musi składać je po indeksie i identyfikatorze.
- `llama-server` może mieć inny rzeczywisty `--ctx-size` niż deklarowany limit modelu; limit musi być wykrywany runtime.
- Operacja MCP przerwana po wysłaniu może mieć nieznany skutek; zapisujące tool calle nie mogą być automatycznie powtarzane.
- UI nie może wykonywać IO ani oczekiwać na model na wątku WinForms.
- Migracje bazy wymagają kopii przed zmianą schematu i szybkiego `integrity_check` przy starcie.

## Wynik Fazy 0

Elementy adaptowane i odrzucone zostały jawnie rozdzielone. Szkielet solution jest tworzony w:

`C:\Users\wawer\Desktop\LocalLLMProject\AgentLlama`
