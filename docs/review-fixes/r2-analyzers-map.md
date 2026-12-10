# Раунд 2, поток analyzers-map: отчёт

Ветка `fix/rv2-analyzers-map` (основа `fix/review-2026-12` = `7f5c45b`). Решение: [ADR-039](../../adr/ADR-039-analyzers-map-and-store-like-a-database.md).

## Находки

| Находка | Статус | Чем доказано |
|---|---|---|
| rereview-core Н3, reprobe-a Н2: ложные KOTO005 на `Combine`, `is { IsFailure: true }`, `switch` по `IsSuccess`, LINQ; подсказка при `await` повторяет выражение | ✅ Исправлено. Проверка `Result.Combine(…)` (напрямую или через непереписанную локальную) проверяет части; паттерны (`is`, `is not`, `and`/`or`, `{ IsSuccess: true, Value: var v }` с порядком подпаттернов); ветви `switch`; LINQ после `Where(r => r.IsSuccess)` через шаги, сохраняющие элементы. Для выражения подсказка «положи в переменную», вне метода-результата — без `return …Errors` | `tests/Koto.Analyzers.Tests/UncheckedValueTests.cs`: `A_guard_on_the_combined_result_makes_its_parts_safe`, `A_combined_result_that_is_written_over_or_leaves_a_part_out_proves_nothing`, `A_pattern_that_checks_the_result_counts`, `A_pattern_that_reads_the_value_before_the_check_is_reported`, `A_switch_on_the_outcome_knows_which_arm_succeeded`, `The_wrong_arm_of_a_switch_is_reported`, `A_filter_on_success_makes_the_values_after_it_safe`, `A_filter_on_failure_is_no_proof`, `A_value_read_off_an_expression_is_told_to_keep_the_result_first`, `Outside_a_method_that_answers_a_result_the_hint_does_not_return_errors` (случаи T2–T6 пробы `rereview-core/analyzer/Cases.cs`) |
| Ф9: эталон Shop с `#pragma KOTO005`, двойной разбор в `RegisterCustomer` | ✅ Исправлено: хендлер разбирает почту один раз и привязывает отказ к полю; `RegisterCustomerValidator` удалён; сниппет `koto/validator` — `PlaceOrderValidator`. В `samples/` нет ни одного `#pragma` | `Shop.Behaviour.Tests` (41, в т. ч. «неверная почта → 400 `shop.email.malformed`, поле `email`», «без почты → 400 `general.value.is-required`»), `Shop.Tests/ShopScenarioTests.A_malformed_address_is_refused_before_anything_is_stored` |
| rereview-core Н8: KOTO004 на `missing-postcode` / `unknown-currency`; KOTO003 на любом параметре `code` | ✅ Исправлено. KOTO004 — только целый сегмент (`missing`, `unknown`, …) и окончания `-not-found`; KOTO003 — только константа, которая доходит до `Error(code, …)` по цепочке `base`/`this`/основного конструктора, в т. ч. из другого файла | `ErrorCodeTests.cs`: `A_code_that_only_mentions_a_missing_part_is_not_not_found` (4 кода), `A_parameter_named_code_that_does_not_reach_the_error_code_is_not_checked` (`ProviderRejected("E42")` из пробы), `A_code_that_reaches_the_base_through_a_chain_of_constructors_is_checked`, `A_record_declared_in_another_file_is_followed_there` |
| rereview-core Н4: две копии классификатора, карта показывает 422 вместо 429/503 | ✅ Исправлено: `ErrorHttpStatus` в `Koto.Application`, на него переключены `KotoApiOptions.StatusCodeFor` и `DomainMap`; копия `Koto.Testing/Inspection/HttpStatus.cs` удалена | `tests/Koto.Application.Tests/ErrorHttpStatusTests.cs` (17 случаев), `DomainMapBehaviourTests.The_map_shows_the_status_the_API_answers`; `Koto.Api.AspNetCore.Tests` (59) зелёные без изменений |
| rereview-core Н5: `ForField` привязывает последнюю группу, дубли строк | ✅ Исправлено: привязка по потоку данных (локальные и поля state machine, копирования, ошибка, созданная после чтения); ответ показывается один раз | `DomainMapBehaviourTests`: `ForField_binds_the_result_it_is_called_on_and_no_answer_is_listed_twice` (форма пробы `ChangeContactHandler`: 429, 503, поля `title`/`subtitle`), `…_in_an_async_handler_too` (Debug и Release) |
| reprobe-b N8: `int` с `MustBeValueObject` даёт «обязательно», одна ошибка с двумя статусами | ✅ Исправлено: значимый тип не бывает пустым для валидатора; ошибка, привязанная валидатором к полю, не повторяется из хендлера без поля | `An_error_the_validator_answers_first_is_not_listed_again_with_another_status` |
| Строгая привязка в таблице ответов команды | ✅ Сделано: первая строка команды `general.value.is-required | 400 | поля | binding` (ненулевые параметры без значения по умолчанию; `T?` необязателен, как в ADR-038); у запросов строки нет | `A_command_lists_every_answer_…`, `A_query_has_no_binding_row`, `samples/Shop/docs/domain-map.md` (у `CancelOrderCommand` появилась строка с `reason`) |
| rereview-core Н10, reprobe-a Н3: `ShouldBeCovered` засчитывает непрогоняемый код и `Skip`, не засчитывает проверку по коду; `Scenario.Fails<T>` смотрит первую ошибку | ✅ Исправлено: обход от тестовых методов (xUnit/NUnit/MSTest/TUnit, без пропущенных) по вызовам в тестовой сборке; проверка по коду засчитывается (строка в методе или в `[InlineData]`); `Fails<T>` и `Fails(code)` ищут среди всех ошибок | `CatalogChecksTests`: `Only_code_a_test_runs_counts` (форма пробы `NeverRuns` + `[Fact(Skip)]`), `A_helper_a_test_calls_and_a_check_by_code_count`; `ScenarioTests.An_expected_refusal_is_found_among_all_the_errors_not_only_the_first` |
| Решение владельца 3, reprobe-a Н1, core Н11: хранилище в памяти делит экземпляры; `Shop.Api` тянет `Koto.Testing` | ✅ Исправлено: копия на единицу работы (копирование графа полей — обоснование в ADR-039 §2.6), версия и атомарная проверка при коммите → `DBConcurrencyException`, как у EF; запись только изменённого; откат ничего не оставляет. `Shop.Api` — своё маленькое хранилище, без ссылки на `Koto.Testing` | `InMemoryPersistenceTests`: `A_rollback_undoes_the_changes_made_to_a_loaded_aggregate` (форма пробы `InMemoryIsolation`), `Every_unit_of_work_reads_its_own_copy_…`, `Committing_over_a_change_committed_first_is_a_conflict_like_in_a_database`, `Reading_an_aggregate_another_unit_of_work_changes_is_no_conflict`, `Deleting_what_another_unit_of_work_changed_first_is_a_conflict_too`, `Parallel_commands_on_one_aggregate_are_repeated_after_a_conflict_and_none_is_lost` (20 параллельных команд, `TransactionBehavior`; с `maxAttempts: 1` тест падает — конфликты реальные). `Shop.Behaviour.Tests/ShipsWithoutTestPackages` |
| reprobe-a Н5: доменный сервис и факты на стыке не видны в карте | ✅ Сделано: раздел «Domain services and facts» (методы с отказами), вызовы видны в командах | `Facts_and_rules_outside_the_aggregates_have_a_section_of_their_own` (фикстура `MemberStanding`, `Calendar`) |
| reprobe-a Н4: карта не показывает условий отказов | ❌ Не делаем, обоснование в ADR-039 §2.8: условие из IL не восстановить, PDB и исходники делают карту зависимой от сборки (сейчас Debug и Release дают одинаковый файл). Ограничение записано в README Koto.Testing | — |

Прогоны: `dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок. Тесты: Koto.Analyzers.Tests 59, Koto.Testing.Tests 143 + 1
skipped (намеренно пропущенный тест — часть проверки покрытия), Koto.Application.Tests 158, Koto.Api.AspNetCore.Tests 59,
Koto.Api.FastEndpoints.Tests 36, Koto.Domain.Tests 126, Koto.Validation.Tests 43, Koto.Testing.Integration.Tests 9,
Shop.Tests 36 (Debug и Release, карта одна), Shop.Behaviour.Tests 41 — зелёные. `python3 scripts/sync-snippets.py --check`
проходит. Docker поток не запускал.

## Ломающие изменения

**KOTO005 hint text.** The message is different for a value read off an expression and outside a method that returns a
result. Code does not change; only tools that match the message text do.

**KOTO003 checks only what reaches `Error(code, …)`.** A constant passed to a parameter named `code` that ends up in the
message is no longer reported — nothing to change. A code forwarded through a chain of constructors (`: this(…)`, a
primary constructor of an intermediate record) is now checked where the literal is written:

```csharp
// before: compiled (the parameter was not named "code"); throws when the rule refuses
public abstract record Coded(string Kind, string Text) : Error(Kind, Text);
public sealed record Gone(string What) : Coded(What, "Gone.");
Error gone = new Gone("Shop.Gone");

// after: KOTO003 on "Shop.Gone" — write a valid code
Error gone = new Gone("shop.item.gone");
```

**The in-memory unit of work reads a copy.** Every `InMemoryUnitOfWork` gets its own copy of a stored aggregate; within one
unit of work it is the same instance. A test that compared instances across units of work compares data instead:

```csharp
// before
(await new InMemoryCards(new InMemoryUnitOfWork(store)).GetByIdAsync(card.Id)).Should().BeSameAs(card);

// after
(await new InMemoryCards(new InMemoryUnitOfWork(store)).GetByIdAsync(card.Id))!.Id.Should().Be(card.Id);
```

A commit over an aggregate another unit of work committed after this one read it throws
`System.Data.DBConcurrencyException` and writes nothing (`TransactionBehavior` repeats the command, as with EF Core). Adding
an aggregate whose id is already stored throws `InvalidOperationException` instead of overwriting it. A rollback forgets
every change made to loaded aggregates.

**`ErrorCatalog.ShouldBeCovered` counts only code a test runs.** An error named only in a helper nobody calls, or in a
skipped test, is reported. Name it in a test that runs — by type or by code:

```csharp
// before: counted, although it never runs
[Fact(Skip = "later")] public void Fine_is_refused() => result.Should().BeFailureWith<NoFineToPay>();

// after: a test that runs, or the code where the code is the contract
[Fact] public void Fine_is_refused() => result.Should().BeFailureWith("library.fine.nothing-to-pay");
```

**`Scenario.Fails<T>` / `Fails(code)` look among all the errors.** A step that failed with the expected error in the
second place now passes; a step expected to fail "first with X" has no separate check any more (use `BeFailureWith<T>` on
the result for that).

**The domain map changes once.** Every command's table starts with a `binding` row (`general.value.is-required` for the
non-nullable constructor parameters); a validator's `general.value.is-required` on those fields is gone; `ForField` rows
bind to the right fields; `*.rate-limited` is 429 and `*.upstream-*` 503/504/502; a new section "Domain services and
facts" may appear. Run the tests once and commit the rewritten `docs/domain-map.md`.

**`HttpStatus` (internal to Koto.Testing) is gone; the classifier is public: `Koto.Application.ErrorHttpStatus.Of(code,
boundToField, fallback = 422)`.** `KotoApiOptions.StatusCodeFor` answers the same as before.

**Shop sample.** `RegisterCustomerValidator` is removed: the handler parses the email once.

```csharp
// before
public sealed class RegisterCustomerValidator : AbstractValidator<RegisterCustomerCommand>
{
    public RegisterCustomerValidator() => RuleFor(command => command.Email).MustBeValueObject(Email.Create);
}
// handler
#pragma warning disable KOTO005 // checked by RegisterCustomerValidator
var email = Email.Create(command.Email).Value;
#pragma warning restore KOTO005

// after: no validator, one parse
var email = Email.Create(command.Email);
if (email.IsFailure) return email.Errors.ForField(nameof(command.Email));
```

`Shop.Api` no longer calls `AddKotoInMemoryPersistence()`; it has its own storage in `Infrastructure/InMemoryStorage.cs`.

## Что поменять в скилле

- **Конвенция KOTO005 (error-model.md:59, SKILL.md таблица механизмов).** Механизм теперь признаёт `Combine`, паттерны,
  `switch`, LINQ-фильтр. Строку можно сократить до «`.Value` только после проверки — любая обычная форма проверки годится;
  `#pragma` не нужен никогда». Добавить: «значение, прочитанное с выражения (`(await Send(…)).Value`), — сначала в переменную».
- **Двойной разбор «валидатор + хендлер» убрать как приём** (error-model.md:119, dotnet-service.md:178 — пример
  `RegisterCustomerValidator`). Новое правило: значение, которое нужно хендлеру, хендлер разбирает сам и привязывает отказ
  `ForField`; валидатор — для того, что проверяет только запрос (присутствие, форма, значение, которое хендлеру не нужно,
  `MustBeValueObjectOrNull` для необязательного). Пример валидатора — `PlaceOrderValidator` из Shop.
- **Хранилище в памяти** (dotnet-service.md:44, 271, 311, 396). «writes land on commit, like a database» теперь правда целиком:
  своя копия на единицу работы, конфликт `DBConcurrencyException` → повтор, откат ничего не оставляет. Убрать фразу
  «`samples/Shop` runs the same wiring on `AddKotoInMemoryPersistence()`»: Shop.Api — своё хранилище, `AddKotoInMemoryPersistence`
  — для тестов и сценариев; прототип-консоль может взять его, понимая, что это тестовый пакет. Исправить комментарий
  `// Orders : InMemoryRepository<Order, OrderId>, IOrderRepository` на форму с конструктором
  `(InMemoryUnitOfWork unitOfWork)` (reprobe-a Н8).
- **`ShouldBeCovered`** (domain-as-spec.md:246, error-model.md:30, 184): «named by a test that runs (not skipped); by type or by
  code». Механизм проверяет; отдельная конвенция «не прячь тест за Skip» не нужна.
- **`Scenario.Fails`** (domain-as-spec.md:265): ищет среди всех ошибок шага.
- **Карта домена** (SKILL.md:126 «read the diff of the map»): в карте есть строка `binding`, раздел «Domain services and
  facts»; условий отказов в карте нет — смену условия читать в диффе кода.
- **KOTO004** (error-model.md:30): «код, который говорит "не найдено" другими словами (`missing`, `unknown` целым сегментом)»;
  `missing-postcode` — нормальный код отказа.
- Таблица статусов в error-model.md:156 уже верна; добавить, что классификатор один — `ErrorHttpStatus` (карта = API).

## Чужие файлы

- `src/Koto.Api.AspNetCore/KotoApiOptions.cs` (поток api-binding) — минимальная правка по заданию: тело классификатора в
  `StatusCodeFor` заменено вызовом `ErrorHttpStatus.Of(...)`, XML-док ссылается на него. Поведение то же
  (`Koto.Api.AspNetCore.Tests` без изменений зелёные). При слиянии с api-binding конфликт возможен только в этих строках.
- `src/Koto.Application/Errors/ErrorHttpStatus.cs` — новый файл в чужом пакете (по заданию).
- `src/Koto.Domain/README.md` — таблица анализаторов (KOTO003/004/005): описание новых форм проверки; анализаторы едут в пакете Koto.Domain.
- `README.md` (корень) — абзац перед сниппетом `koto/validator` («A value is parsed once…») и сам сниппет, переписанный
  `scripts/sync-snippets.py` (сниппет теперь `PlaceOrderValidator`). Без этого `--check` не проходит.
- `tests/Koto.Application.Tests/ErrorHttpStatusTests.cs` — новый тест в чужом тестовом проекте.
- `skills/koto/**`, `docs/migrations/**`, `PLAN.md`, `CLAUDE.md`, `src/Directory.Build.props` не тронуты.
