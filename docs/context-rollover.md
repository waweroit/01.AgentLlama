# Zarządzanie kontekstem i rollover

## Budżet

Runtime oblicza:

```text
MaximumInputTokens = ContextSize - ReservedOutputTokens - SafetyMarginTokens
Usage = CurrentInputTokens / MaximumInputTokens
```

Limit kontekstu jest ustalany w kolejności:

1. `Context.ContextSizeOverride`, gdy jest większy od zera,
2. właściwości wykryte z endpointu `llama-server /props`,
3. bezpieczny fallback 32768.

Dokładny koszt promptu jest pobierany z:

```text
/v1/chat/completions/input_tokens
```

Gdy endpoint jest niedostępny, runtime używa konserwatywnego estymatora znakowego i zapisuje ostrzeżenie.

## Progi

Domyślne progi odnoszą się do `MaximumInputTokens`:

```text
72% SoftCompression
84% HardCompression
90% SessionRollover
96% Emergency
```

### SoftCompression

Starsze wiadomości są usuwane z bieżącej paczki promptu i zastępowane jawnym blokiem `COMPRESSED PRIOR CONTEXT`. Pełna treść pozostaje w SQLite.

### HardCompression

Zachowywana jest mniejsza liczba ostatnich wiadomości. Wyniki narzędzi w kontekście są ograniczone znakowo, natomiast pełny wynik pozostaje w tabeli `ToolCalls`.

### SessionRollover i Emergency

Przed następnym requestem wykonywane są:

1. checkpoint `SessionRollover`,
2. strukturalny rolling summary,
3. `ContinuationPacket`,
4. zamknięcie starej sesji,
5. utworzenie nowej sesji z `ParentSessionId`,
6. aktualizacja `TaskRuns.ActiveSessionId`,
7. zapis pakietu kontynuacyjnego jako wiadomości `Internal`,
8. kontynuacja tego samego `PlanStep`.

Elementy 2–7 są utrwalane atomowo przez store SQLite.

## Continuation packet

Pakiet jest płaskim, ograniczonym rozmiarowo snapshotem. Zawiera co najmniej:

- identyfikator tasku,
- skrócony cel i workspace,
- wersję oraz status planu,
- ograniczoną listę ukończonych kroków,
- skrócony aktualny krok i kryteria,
- ostatnie evidence,
- następne działanie,
- ograniczenia,
- numer nowej sesji,
- identyfikator poprzedniej sesji.

Runtime nie serializuje wcześniejszych wiadomości zaczynających się od `CONTINUATION PACKET` ani `RECOVERY STATE`. Każde pole tekstowe jest ograniczone, a cały pakiet podlega ustawieniu:

```json
"ContinuationPacketMaxChars": 32768
```

Store SQLite ma dodatkowy, niezależny hard limit 262144 znaków. Pakiet przekraczający limit nie jest zapisywany.

Nowa sesja ładuje wyłącznie wiadomości należące do aktywnej sesji. Nie pobiera ostatnich wiadomości całego tasku, dlatego wcześniejsze pakiety nie mogą zostać rekurencyjnie zagnieżdżone.

## Pasek UI

Pasek stanu wyświetla:

```text
CurrentInputTokens / MaximumInputTokens / Usage
## Ochrona przed pętlą rolloveru

Jeżeli prompt nadal przekracza próg po utworzeniu nowej sesji, bieżąca próba kroku kończy się i przechodzi do automatycznego recovery. Kolejny packet pozostaje płaski i ma stały limit; nie może zawierać poprzedniego packetu.

Dodatkowe zabezpieczenia:

- kontekst jest budowany tylko z aktywnej sesji,
- stare wewnętrzne wiadomości większe niż 65536 znaków są zastępowane krótką informacją o pominięciu,
- packet ma wersję pełną i kompaktowy fallback,
- persistence odrzuca packet większy niż hard limit,
- UI pokazuje `PRZEKROCZONO LIMIT ×N`, zamiast mylącego procentu liczonego w dziesiątkach tysięcy.

## Testy

`ContextRolloverEndToEndTests` sprawdza podstawowe przejście do nowej sesji.

`RuntimeSafetyRegressionTests.ContextRolloverPacket_IsFlatBoundedAndOnlyActiveSessionMessagesAreLoaded` dodatkowo potwierdza:

- dokładnie jedną nową sesję,
- aktywną historię ograniczoną do bieżącej sesji,
- brak tekstu `CONTINUATION PACKET` wewnątrz JSON packetu,
- zachowanie skonfigurowanego limitu rozmiaru,
- ukończenie tasku po rolloverze.