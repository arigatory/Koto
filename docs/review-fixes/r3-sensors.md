# Раунд 3, поток sensors (ADR-043)

Ветка `fix/rv3-sensors` от `d049ba7`. Бриф: `docs/koto-review-2026-12/fix3-briefs/sensors.md`, решения владельца 4 и 5.

## Что сделано

1. **KOTO006 (ошибка) — команда не отправляет команду.** Новый `src/Koto.Analyzers/HandlerDependencyAnalyzer.cs`.
   Ловит вызов `SendAsync` диспетчера (любой приёмник: поле, параметр, свойство, `GetService`) внутри класса, который
   реализует `ICommandHandler<>`, `ICommandHandler<,>` или `IDomainEventHandler<>`, и `ICqrsDispatcher` среди зависимостей
   конструктора — сам или через сервис этого проекта (`IShipping` → `Shipping(ICqrsDispatcher)`). Эндпоинты, задачи,
   консьюмеры и хендлеры запросов не трогаются. `IDomainEventHandler<>` сопоставляется по имени
   `Koto.Application.IDomainEventHandler`1`, в тестах объявлен заглушкой.
2. **KOTO007 (предупреждение) — внешний вызов в транзакции.** `HttpClient` и наследники, `IHttpClientFactory`,
   наследники `ServiceHttpClient` в зависимостях хендлера транзакционной команды (не `INonTransactionalCommand`) и
   обработчика доменного события, тоже через сервисы и интерфейсы с реализацией в этом проекте.
3. **KOTO008 (предупреждение) — второе соединение.** `DbDataSource` (`NpgsqlDataSource`), `DbConnection`,
   `IDbConnection`, `IDocumentStore`, `IDbContextFactory<T>`, второй тип `DbContext` (первый — свой контекст команды, как
   бы он ни был достигнут) — там же. Текст с рецептом «чтение через соединение и транзакцию команды».
4. **KOTO005 (Н-2 review3-core).** Проверка признаётся у `if` с `else`/`else if` и у `if (IsSuccess) … else return`,
   у `case` оператора `switch` (`case true:`, `case { IsSuccess: true }:`), через `bool` (`var failed = r.IsFailure;`), у
   свойства переменной или параметра (`parsed.Email`), при чтении через `?.` (сниппет скилла `phone?.Value`).
   Пропуск закрыт: запись нового результата между проверкой и чтением — в саму переменную, в её владельца
   (`parsed = …`), в часть `Combine` после `Combine`, в цикле после чтения — снимает проверку; повторная проверка после
   записи снова делает чтение безопасным.
5. README `Koto.Domain`, раздел Analyzers: три строки таблицы и два предложения. ADR-043.

Проверка: `dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок; `Koto.Analyzers.Tests` — 72 из 72 (было 59: +5
KOTO005, +8 новых правил); `python3 scripts/sync-snippets.py --check` — чисто. Пробы ревью прогнаны через анализаторы:
`analyzer3/Cases3.cs` — A1 теперь KOTO005, A2–A5 чистые, A10 (`while`) по-прежнему KOTO005 (не в брифе);
`skillcheck/Phone.cs` — чистый. Docker не нужен, контейнеров нет.

## Договорённость с events-one-road (исключение диспетчера, решение 4)

Анализатор не видит хендлер, собранный не по интерфейсу, и не работает в тестовых проектах, поэтому рантайм-отказ
нужен. Предлагаю тип и текст, совпадающий с KOTO006:

- тип: `InvalidOperationException` (ошибка программиста, не отказ домена — не `AppResult`);
- текст: `"'{inner command}' is sent while '{outer command}' is handled: a command never sends another command. Raise a
  domain event and react to it, move the shared logic into a domain or application service, or let the caller (an
  endpoint, a job, a consumer) send the commands one after another, each in its own transaction. (KOTO006)"`.

Тест исключения в тестовом проекте компилируется без `#pragma`: KOTO006–008 тестовые проекты не проверяют.

## Ломающие изменения

New compiler errors and warnings in projects that reference `Koto.Domain`.

`KOTO006` (error) — a handler of a command or of a domain event sends a command:

```csharp
// Before: compiled
public sealed class PlaceOrderHandler(IOrderRepository orders, ICqrsDispatcher dispatcher) : ICommandHandler<PlaceOrder>
{
    public async Task<AppResult> HandleAsync(PlaceOrder command, CancellationToken ct = default)
    {
        // …
        return await dispatcher.SendAsync(new ReserveStock(command.Lines), ct); // KOTO006
    }
}

// After: the second aggregate reacts to the domain event, in the same transaction (ADR-040)
public sealed class ReserveStockWhenPlaced(IStockRepository stock) : IDomainEventHandler<OrderPlaced>
{
    public async Task<AppResult> HandleAsync(OrderPlaced placed, CancellationToken ct)
    {
        var item = await stock.GetByIdAsync(placed.Sku, ct);
        if (item is null) return new StockItemNotFound(placed.Sku);
        return item.Reserve(placed.Quantity);
    }
}
// …or the endpoint sends PlaceOrder, then ReserveStock, each in its own transaction.
```

`KOTO007` (warning) — another service is called inside the command's transaction:

```csharp
// Before: no warning
public sealed class PayHandler(PaymentsClient payments, IOrderRepository orders) : ICommandHandler<Pay> { … }

// After: call the partner first, then send the command with its answer…
var charge = await payments.ChargeAsync(request, ct);           // in the endpoint or job
return await dispatcher.SendAsync(new MarkPaid(id, charge.Id), ct);
// …or mark the command non-transactional and commit where the handler chooses
public sealed record Pay(Guid OrderId) : ICommand, INonTransactionalCommand;
```

`KOTO008` (warning) — a second connection next to the command's transaction:

```csharp
// Before: no warning; with N parallel commands on a pool of N, all of them fail
public sealed class ShipHandler(IOrderRepository orders, NpgsqlDataSource data) : ICommandHandler<Ship> { … }

// After: read through the command's own connection and transaction
public sealed class ShipHandler(IOrderRepository orders, ShopDbContext db) : ICommandHandler<Ship>
{
    // db.Database.GetDbConnection() and db.Database.CurrentTransaction are the command's own.
}
```

`KOTO005` now reports a result written over after its check:

```csharp
// Before: compiled, threw on a refusal of the second call
var email = Email.Create(first);
if (email.IsFailure) return email.Errors;
email = Email.Create(second);
return email.Value;                 // KOTO005

// After: check the new result, or keep it in its own variable
var other = Email.Create(second);
if (other.IsFailure) return other.Errors;
return other.Value;
```

A project that treats warnings as errors gets `KOTO007`/`KOTO008` as errors; lower them in `.editorconfig`
(`dotnet_diagnostic.KOTO007.severity = suggestion`) where the call or the read is deliberate.

## Что поменять в скилле (делает интегратор)

- `SKILL.md`, таблица «What the build … already check»: строка
  `| A command never sends a command — compose through a domain event; the caller sequences commands | KOTO006 (error) |`
  и строка `| No HTTP call and no second connection inside a transactional command | KOTO007 / KOTO008 (warnings) |`.
- `SKILL.md:87` (KOTO005): `.Value` only after a check (`if`/`else`, pattern, `switch`, a `bool`, `Combine`, `?.`, LINQ
  `Where(r => r.IsSuccess)`); a result written over must be checked again.
- `domain-as-spec.md:149`: сниппет с `phone` менять не нужно, естественное продолжение `phone?.Value` проходит.
- Решение 5(г), одна строка (например, в `dotnet-service.md` рядом с транзакцией команды):
  > The transaction holds a pool connection for the whole handler: in the review, 6 of 12 commands that called a 1.5 s
  > partner inside the handler failed on a pool of 3, and 3 parallel commands that opened a second connection failed
  > all at once — call partners before or after the command (`KOTO007`) and read through the command's own connection (`KOTO008`).

## Расхождения

- `CLAUDE.md` (раздел Result…): «Анализаторы … ADR-028, ADR-033» перечисляет KOTO001–005 — добавить KOTO006–008 и
  ADR-043 (интегратор).
- `docs/migrations/0.4-to-0.5.md` и `PackageReleaseNotes`: новые правила — интегратор (код до/после выше).
- Остались вне брифа: KOTO005 A10 (`while (r.IsFailure) r = …;` затем `r.Value`) — ложное срабатывание; пропуски
  KOTO001/002 (`r.Errors.First()`, `r.Errors[0]`, результат в поле).

## Развилки для владельца

1. **Порт в другом проекте.** В Clean Architecture `IPayments` объявлен в Application, `PaymentsClient : ServiceHttpClient`
   — в Infrastructure; анализатор Application реализации не видит, KOTO007/008 молчат. Варианты: (а) принять, нагрузку
   ловит гистограмма `koto.transaction.duration` (5б) — рекомендую; (б) стартовая проверка по контейнеру (реализации
   известны) — новый механизм, противоречит решению 7; (в) атрибут на порт — второй способ.
2. **`ICqrsDispatcher` в хендлере команды ради `QueryAsync`.** По брифу зависимость — уже ошибка. Варианты: (а) так и
   оставить — запрос внутри команды идёт через репозиторий/чтение в транзакции команды (сейчас); (б) ругаться только на
   `SendAsync` и на зависимость сервиса, который зовёт `SendAsync`.
3. **KOTO008 и обработчики доменных событий.** Бриф 5(в) называет хендлер команды; я включил и обработчик доменного
   события, потому что он работает в той же транзакции (ADR-040). Убрать — одна строка в `Handles`.
4. **Тестовые проекты.** KOTO006–008, как и KOTO005, их не проверяют (тест строит неправильный хендлер нарочно,
   рантайм-исключение events-one-road проверяется тестом). Альтернатива — проверять и глушить `#pragma` в тесте.

## Чужие файлы

- `src/Koto.Messaging.Wolverine/DomainEvents/DomainEventReaction.cs` (events-one-road): `#pragma warning disable KOTO006`
  вокруг `DomainEventReactionHandler` — это вложенная команда ADR-036, без прагмы ветка не собирается. Файл удаляется
  ADR-040; при слиянии конфликт «изменён/удалён» решается удалением.
- `src/Koto.Domain/README.md`, раздел Analyzers — минимальная правка по брифу.
- `adr/ADR-043-handler-sensors.md` — новый.

## Что удалено

Ничего: поток добавляет датчики. Строки `src` по владению (`src/Koto.Analyzers/*.cs`): на `d049ba7` — 882, сейчас —
1 248 (+249 `HandlerDependencyAnalyzer.cs`, +117 `UncheckedValueAnalyzer.cs`: пути вместо одного символа, `switch`-оператор,
`bool`, `?.`, перезапись после проверки). Механизмов и опций не добавлено — только запреты; вычитание раунда делают
events-one-road и api-answers.
