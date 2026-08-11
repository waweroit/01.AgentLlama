# Pamięć semantyczna

## Cel

Zakładka `Memory` nie pokazuje historii rozmowy ani logów. Przechowuje wyłącznie trwałe informacje, które mogą być użyte ponownie przez agenta:

- fakty o środowisku lub projekcie,
- podjęte decyzje,
- ograniczenia,
- preferencje użytkownika,
- ważne artefakty i ścieżki,
- lekcje oraz powtarzalne wzorce błędów,
- otwarte problemy wymagające kontynuacji.

Nie są zapisywane:

- bieżący komentarz modelu,
- surowe logi i pełne wyniki narzędzi,
- tymczasowy postęp pojedynczej tury,
- sekrety i tokeny,
- przypuszczenia bez wystarczającej pewności,
- duplikaty istniejących wpisów.

## Powstawanie pamięci

Przy `complete_step` albo `complete_task` agent może zwrócić 0–3 rekordy `memoryCandidates`:

```json
{
  "scope": "Workspace",
  "category": "Decision",
  "memoryKey": "project.build.configuration",
  "content": "Use Release configuration for final verification builds.",
  "tags": ["build", "release"],
  "importance": 85,
  "confidence": 0.95
}
```

Dozwolone zakresy:

- `Task` — informacja użyteczna tylko dla bieżącego tasku,
- `Workspace` — informacja związana z konkretną ścieżką roboczą,
- `Global` — informacja ogólna, np. trwała preferencja użytkownika lub fakt środowiskowy.

Dozwolone kategorie:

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

`memoryKey` jest stabilnym kluczem deduplikacji. Ponowny zapis tego samego zakresu, workspace/tasku, kategorii i klucza aktualizuje rekord zamiast tworzyć kopię.

## Używanie pamięci przez agenta

Przed każdym krokiem runtime ładuje wyłącznie aktywne, niewygasłe wpisy:

1. `Global`,
2. `Workspace` pasujące do bieżącej ścieżki,
3. `Task` pasujące do bieżącego tasku.

Wpisy są rankingowane według:

- `Pinned`,
- ważności,
- confidence,
- zgodności słów z celem i aktualnym krokiem,
- bliskości zakresu: Task, Workspace, Global.

Blok `SEMANTIC MEMORY` jest ograniczony przez:

```json
"SemanticMemoryTokenBudget": 1500
```

Pamięć jest kontekstem, nie evidence. Jeżeli pamięć koliduje z aktualnym wynikiem narzędzia, pierwszeństwo ma aktualny stan zewnętrzny.

## Zakładka Memory

Zakładka pokazuje:

- `Scope`,
- `Category`,
- `Memory key`,
- `Workspace`,
- `Task`,
- `Tags`,
- `Content`,
- `Importance`,
- `Confidence`,
- `Source`,
- `Pinned`,
- `Active`,
- czas ostatniej aktualizacji.

Filtry:

- zakres,
- kategoria,
- wyszukiwanie po kluczu, treści i tagach,
- opcjonalne pokazanie nieaktywnych wpisów.

Edytowalne są:

- treść,
- ważność,
- `Pinned`,
- `Active`.

Pusta tabela oznacza, że żaden ukończony krok nie zwrócił dotąd trwałego `memoryCandidate` pasującego do filtrów. UI wyświetla wtedy jawny opis zamiast pustej, nieopisanej siatki.

## Bezpieczeństwo zakresów

Pamięć `Workspace` z jednego katalogu nie jest przekazywana taskom działającym w innym katalogu. Pamięć `Task` nie jest przekazywana innemu taskowi. `Global` jest dostępna dla wszystkich tasków.
