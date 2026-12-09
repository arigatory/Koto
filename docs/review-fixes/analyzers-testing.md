# Поток analyzers-testing: отчёт

Ветка `fix/rv-analyzers-testing` (основа `fix/review-2026-12` = main `2f1f41a`). Решение: [ADR-033](../../adr/ADR-033-behaviour-from-code.md).

## Находки

| Находка | Статус | Чем доказано |
|---|---|---|
| review-core Ф5: код ошибки проверяется при компиляции, с подсказкой и подсказкой класса статуса | ✅ Исправлено: **KOTO003** (ошибка, неверный формат + предложенный код), **KOTO004** (предупреждение, «похоже на не найдено, а ответит 422») | `tests/Koto.Analyzers.Tests/ErrorCodeTests.cs` (11 тестов, в т. ч. сверка регулярки с `ErrorCode.Pattern`) |
| review-core Ф6: дыры KOTO001/KOTO002 | ✅ Исправлено всё из таблицы Ф6: `o?.Cancel()`, непрочитанная переменная-результат, `ConfigureAwait` без `await`, `Result.Failure(x.FirstError)`, `EnrichedError.From(x.FirstError)`, `?:`, присваивание, `FirstError` через переменную. Остатки — ADR-033 §5 | `DiscardedResultTests.cs` (+4), `FirstErrorReturnedTests.cs` (+3). Все 15 случаев пробы `probes/review-core/analyzer/Cases.cs` отмечены (кроме C3/C4 — это не правила анализатора; C3 закрыт проверкой часов) |
| review-core Ф6, probe-a п.10: `.Value` без проверки | ✅ Исправлено: **KOTO005** (ошибка), простой анализ доминирующей проверки, тестовые проекты исключены | `UncheckedValueTests.cs` (8 тестов) |
| review-core Ф7: `Layers.DomainShouldNotReadTheClock` | ✅ Сделано. IL-скан всех методов доменной сборки (лямбды, `async`, конструкторы) и того, что они вызывают в `Koto.Domain`. `Guid.NewGuid` разрешён внутри `StronglyTypedId<>` | `tests/Koto.Testing.Tests/ClockTests.cs`, фикстура `tests/Fixtures/ClockDomain`. **На Shop проверка падает только из-за базового `DomainEvent`** (`Guid.NewGuid`/`UtcNow` в конструкторе, поток app-api-domain): тест `The_domain_takes_the_time_as_a_parameter` в `samples/Shop/Shop.Tests/ArchitectureTests.cs` стоит со `Skip`, интегратору — снять после слияния ADR-034 |
| review-core п.4, probe-a п.7, probe-b M7: `DomainMap` v2 | ✅ Сделано: `refuses`/`raises` у операций и фабрик (в порядке проверок кода), `<summary>` операций, `TimeSpan` словами, HTTP в каталоге ошибок, для команд и запросов — вызываемые операции, события и таблица ответов (код, HTTP по правилам `KotoApiOptions`, поле, тип, источник), ошибки валидаторов (`MustBeValueObject(X.Create)`, правила `Koto.Validation`, встроенные правила FluentValidation по имени), обогащённые ошибки в полной форме. `samples/Shop/docs/domain-map.md` перегенерирована | `DomainMapBehaviourTests.cs` (9 тестов на фикстуре `tests/Fixtures/Meetups`), `DomainMapTests.cs`, `HttpStatusTests.cs` (сверка с `KotoApiOptions`) |
| `ErrorCatalog.ShouldBeCovered` | ✅ Сделано и подключено в Shop; недостающие тесты Shop дописаны (`CustomerNotFound`, `EmailAlreadyRegistered` — в сценариях) | `CatalogChecksTests.cs`; `Shop.Tests/ArchitectureTests.Every_error_is_named_by_a_test` |
| probe-a п.6: сценарный помощник | ✅ `Koto.Testing.Scenarios.Scenario`: `Succeeds`/`Fails<T>`/`Fails(code)` через `ICqrsDispatcher`, scope на шаг, при расхождении — вся история шагов. Пример в Shop | `ScenarioTests.cs` (7 тестов), `samples/Shop/Shop.Tests/ShopScenarioTests.cs` (4 сценария, в т. ч. стык правил «уже отменён» × «окно закрыто») |
| probe-a п.9, probe-b M5: `BeSuccess().Which`; подсказка `HaveError<T>` | ✅ Сделано | `SuccessAndHintTests.cs` (5 тестов) |
| review-core Ф13: детерминированная проверка обогащения | ✅ `ErrorCatalog.EnrichmentShouldBeComplete(assemblies)`: по IL каждого хендлера — какие ошибки он может ответить; если у ошибки есть полная форма, хендлер обязан её построить. Подключено в Shop (там полных форм нет — проходит) | `CatalogChecksTests.cs` (фикстура: `JoinMeetupHandler` обогащает, `QuickJoinHandler` — нет и отмечен) |

**После перебазирования на `fix/review-2026-12`** (app-api-domain, ef-consistency, outbox-es): проверка часов на Shop
включена без `Skip` (`DomainEvent` больше не читает часы; ленивый `EventId` признан местом рождения идентичности, как
`OrderId.New()`); сценарии Shop подключены как `Shop.Api`: `AddValidationBehavior().AddTransactionBehavior()` +
`AddKotoInMemoryPersistence()` + `InMemoryRepository`; карта Shop больше не показывает отказ `Email.Create` у
`RegisterCustomerCommand` без поля — хендлер читает `.Value` сразу (анализ карты это теперь учитывает, тест на фикстуре
`RenameMeetupCommand`); `ShouldBeCovered` проходит. Два места, где KOTO003/KOTO005 встретили намеренный код app-api-domain,
помечены `#pragma` с причиной: `Shop.Application/Customers/RegisterCustomer.cs` (значение уже разобрано валидатором) и
`tests/Koto.Domain.Tests/ErrorTests.cs` (тест рантайм-проверки кода).

Прогоны до перебазирования: `dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок. Тесты: Koto.Analyzers.Tests 42, Koto.Testing.Tests 130,
Shop.Tests 35 + 1 skipped, Domain 121, Application 107, Validation 32, Api.AspNetCore 42, Api.FastEndpoints 26,
Shop.Behaviour 36, Testing.Integration 8 — зелёные. Docker-контейнеров поток не запускал. `python3 scripts/sync-snippets.py --check` проходит.

## Ломающие изменения

**New compile errors (KOTO001/002/003/005).** Code that compiled on preview.9 may stop compiling:

```csharp
// before: compiled, the refusal was lost
order?.Cancel(reason, now);
var cancelled = order.Cancel(reason, now);   // never read
handler.HandleAsync(command).ConfigureAwait(false);

// after
_ = order?.Cancel(reason, now);              // or check it
var cancelled = order.Cancel(reason, now);
if (cancelled.IsFailure) return cancelled.Errors;
```

```csharp
// before: compiled, only the first error reached the client
return Result.Failure(email.FirstError);
AppResult answer = email.IsFailure ? email.FirstError : AppResult.Ok;

// after
return email.Errors;
AppResult answer = email.IsFailure ? email.Errors : AppResult.Ok;
```

```csharp
// before: compiled, threw ArgumentException (HTTP 500) the first time the rule refused
public sealed record OrderNotFound(Guid Id) : Error("shop.order-not-found", "…");   // KOTO003

// after
public sealed record OrderNotFound(Guid Id) : Error("shop.order.not-found", "…");
// and a warning (KOTO004) for "shop.order.missing": it answers 422, write "shop.order.not-found"
```

```csharp
// before: compiled, threw InvalidOperationException on a refusal
public static readonly Rubles Fine = Rubles.Create(10).Value;   // KOTO005
var email = Email.Create(command.Email);
customers.Add(Customer.Register(email.Value));                   // KOTO005

// after
var email = Email.Create(command.Email);
if (email.IsFailure) return email.Errors;
// a constant that cannot fail: build it without the factory, or keep it and say why:
#pragma warning disable KOTO005 // 10 is a valid amount
public static readonly Rubles Fine = Rubles.Create(10).Value;
#pragma warning restore KOTO005
```

Test projects (xUnit, NUnit, MSTest, TUnit) are not checked by KOTO005.

**The domain map has a new shape.** Operations list `refuses` / `raises`, the error table has an `HTTP` column,
every command and query is a `###` section with a table of answers. Run the tests once and commit the rewritten
`docs/domain-map.md`.

**`BeSuccess()` on `Result<T>` / `AppResult<T>` returns `AndWhichConstraint<…, T>`.** Source-compatible
(`.And` still works); `.Which` is the value:

```csharp
// before
var order = Order.Place(ann, lines, now).Value;
// after
var order = Order.Place(ann, lines, now).Should().BeSuccess().Which;
```

**New in Koto.Testing (additive):** `Layers.DomainShouldNotReadTheClock(assembly, alsoAllowed…)`,
`ErrorCatalog.ShouldBeCovered(tests, catalogs…)`, `ErrorCatalog.EnrichmentShouldBeComplete(assemblies…)`,
`Koto.Testing.Scenarios.Scenario`.

## Что поменять в скилле

Правила, которые теперь проверяет механизм (в скилле можно заменить «помни» на «компилятор/тест скажет»):

| Правило скилла | Механизм |
|---|---|
| Код ошибки — `context.entity.problem`, ≥3 kebab-case сегментов | KOTO003 (ошибка компиляции с предложенным кодом) |
| «Не найдено» — это `*.not-found` (404), иначе 422 | KOTO004 (предупреждение) + колонка HTTP в карте. **Пример в конвенции №5 неточен** (review-core Ф5): `shop.order-not-found` не «не 404», а вообще невалиден (500); тихий случай — `shop.order.missing` → 422 |
| Результат нельзя отбросить | KOTO001, теперь и `?.`, `ConfigureAwait`, непрочитанная переменная |
| Пробрасывать все ошибки, не `FirstError` | KOTO002, теперь и `Failure(x.FirstError)`, `?:`, переменные |
| `.Value` только после проверки | KOTO005 (новое правило; в скилле описать идиому `if (x.IsFailure) return x.Errors;` и что тесты исключены) |
| Модель не читает часы | `Layers.DomainShouldNotReadTheClock` (добавить в список однострочных тестов сервиса) |
| Каждое правило покрыто тестом | `ErrorCatalog.ShouldBeCovered` (добавить в список однострочных тестов) |
| Полная форма ошибки строится в хендлере (`Enrich<T>`) | `ErrorCatalog.EnrichmentShouldBeComplete` |

Новые правила и подсказки для скилла:
- Карта домена — спецификация: после изменения поведения прочитать дифф `docs/domain-map.md` (новые отказы, новые
  ответы команды, их HTTP-статус) и закоммитить его вместе с кодом.
- Сценарный тест (`Scenario`) для правил, которые взаимодействуют (порядок отказов, два агрегата): пример — `ShopScenarioTests`.
- В тестах: `Should().BeSuccess().Which` вместо `.Value`; `HaveError<T>()`, когда ошибка не первая.
- `Guid.NewGuid()` в домене — только в типе id (`OrderId.New()`).
- Скилл: обновить `koto-version`, список правил анализатора (KOTO001–005) и чеклист миграции.

## Чужие файлы

| Файл | Владелец | Что и почему |
|---|---|---|
| `src/Koto.Domain/README.md`, раздел «Analyzers» | app-api-domain | Таблица правил дополнена KOTO003–005 и новыми случаями KOTO001/002. Анализаторы едут в пакете Koto.Domain, их документация живёт в этом README; остальные разделы не тронуты |
| `tests/Koto.Domain.Tests/ErrorTests.cs` | app-api-domain | `#pragma warning disable KOTO003` вокруг `BadCode` с невалидным кодом: тест проверяет рантайм-проверку, которую KOTO003 теперь закрывает при компиляции |
| `samples/Shop/Shop.Tests/ShopScenarioTests.cs` (новый) | (тесты Shop разрешены заданием) | Использует `AddKotoApplication(o => o.AddValidationBehavior(), asm)` + `AddKotoValidation(asm)`. **Если app-api-domain меняет подключение валидации (Ф3), конструктор этого класса надо привести к новой дороге** |
| `samples/Shop/Shop.Tests/Shop.Tests.csproj` | (тесты Shop) | `Microsoft.Extensions.DependencyInjection` 10.0.7 для сценариев |
| `Koto.slnx` | общий | Две новые фикстуры: `tests/Fixtures/Meetups`, `tests/Fixtures/ClockDomain` |

## Заметки для интегратора

- ~~Снять `Skip` с проверки часов~~ — сделано при перебазировании.
- После правок app-api-domain в Shop (Ф9: убрать повторный разбор `Email`, Ф1: `CancelOrderCommand.Reason`) карта
  Shop изменится: тест перепишет `samples/Shop/docs/domain-map.md` один раз. Сейчас карта показывает мёртвую ветку
  Ф9 строкой `shop.email.malformed | 422 | (без поля) | Email.Create` у `RegisterCustomerCommand`.
- Ф11 (свои коды встроенных правил FluentValidation): карта показывает встроенное правило как `validation.…` и
  `rule <Имя>`; если коды станут выводимыми из имени правила, их можно показать точно в `Inspection/Behavior.cs`.
- `EnrichmentGuard` (Koto.Api.AspNetCore, app-api-domain) теперь дублирует детерминированную проверку
  `EnrichmentShouldBeComplete`. Рекомендация: по принципу «одна дорога» оставить рантайм-страж только как
  предупреждение в логе (без исключения в Development) или убрать, указав в README тест как основной механизм.
- Новые анализаторы на всём репозитории не дали срабатываний, кроме двух мест в `Koto.Testing` (`DescribeSuccess`
  читал `.Value` без проверки — исправлено) и намеренного `BadCode` в `ErrorTests`.
