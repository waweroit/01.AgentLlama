# Recovery po restarcie

## Wykrywanie

Przy starcie aplikacja wyszukuje taski w stanie:

```text
Running
Recovering
```

Dla każdego tasku:

1. odczytuje aktywny plan, sesję i kroki,
2. oznacza niedokończone tool calle `Dispatched` jako `UnknownAfterRestart`,
3. tworzy nową sesję `ApplicationRestart`,
4. zapisuje strukturalny stan recovery,
5. stosuje politykę bezpiecznego wznowienia.

## Tool call o nieznanym skutku

Krytyczny przypadek:

```text
Status = Dispatched
CompletedAt = NULL
```

Po restarcie:

```text
Status = UnknownAfterRestart
```

### Read-only lub idempotent

Takie wywołanie może zostać automatycznie ponowione. Wynik jest zapisywany pod istniejącym identyfikatorem tool calla i powstaje checkpoint `Recovery`.

### Narzędzie zapisujące i nieidempotentne

Nie jest automatycznie powtarzane. Task przechodzi do `Blocked` z informacją, że zewnętrzny skutek jest nieznany.

Chroni to przed:

- podwójnym zapisem pliku,
- podwójnym wysłaniem wiadomości,
- ponowną operacją destrukcyjną,
- ponownym uruchomieniem procesu zmieniającego stan.

## Auto-resume

Konfiguracja:

```json
{
  "AutoResume": true,
  "ResumeRequiresConfirmation": false
}
```

Gdy recovery nie wykryje niebezpiecznej operacji i usługi są dostępne, task jest automatycznie wznawiany. W przeciwnym razie pozostaje `Paused` albo `Blocked`.

## Checkpointy

Recovery zapisuje checkpoint zawierający:

- odzyskany tool call,
- sposób obsługi,
- wynik retry albo powód blokady,
- sesję recovery,
- aktualny krok.

## Single instance

Systemowy mutex uniemożliwia równoczesne uruchomienie dwóch instancji `llama-agent.exe` korzystających z tej samej bazy.

## Testy

### Bezpieczny retry

Test store'a sprawdza przejście:

```text
Dispatched -> UnknownAfterRestart -> ponowne Dispatched -> Completed
```

dla narzędzia read-only.

### Zakaz ponowienia zapisu

`UnsafeToolRecoveryTests` tworzy zapisujący, nieidempotentny tool call w stanie `Dispatched`, symuluje restart i potwierdza:

- status `UnknownAfterRestart`,
- utworzenie nowej sesji,
- przejście tasku do `Blocked`,
- dokładnie zero ponownych wywołań MCP.

## Recovery podczas aktywnego wykonania

Błędy modelu i naprawialne błędy narzędzi nie wymagają ręcznego `Resume`.

### Odpowiedź główna a repair JSON

Runtime prowadzi osobny licznik błędnych odpowiedzi głównego modelu. Odpowiedź bez natywnego `tool_call` i bez obiektu JSON nie jest przekazywana do repair modelu. Dzięki temu tekst typu:

```text
Reading the content of the .csproj file...
```

nie może zostać ukryty przez pomocnicze `decision=continue`. Po `MaxInvalidPrimaryResponseRounds` bieżąca próba przechodzi do recovery.

Repair JSON może poprawić wyłącznie składnię lub schemat JSON-like response. Nie może utworzyć ani zmienić terminalnej decyzji `blocked`, `complete_task` lub `fail_task`.

### Terminalny blocker

`blocked` i `fail_task` wymagają obiektu:

```json
{
  "blocker": {
    "type": "permission_denied|external_input_required|missing_dependency|unavailable_tool|external_service_unavailable",
    "evidenceRefs": ["tool-..."],
    "attemptedAlternatives": ["konkretna wykonana alternatywa"]
  }
}
```

Błąd ścieżki, quoting, różnica `LF/CRLF`, nieudany patch, błąd builda lub pojedyncze nieskuteczne podejście nie są trwałym blockerem.

### Powtarzany tool call

Runtime utrwala sygnaturę `toolName + normalized arguments`. Po `RepeatedIdenticalToolFailureLimit` identyczne wywołanie nie jest wykonywane ponownie. Model otrzymuje poprzedni błąd i polecenie zmiany argumentów albo narzędzia. Powtarzanie tej samej nieskutecznej strategii uruchamia recovery.

### Reset licznika recovery

Klucz postępu obejmuje ukończone kroki oraz identyfikatory udanych tool calli. Udany build, run, zapis lub inny zakończony tool call resetuje licznik kolejnych recovery bez postępu. Próg replanu nie jest już liczony wyłącznie jako globalna liczba recovery od początku tasku.
