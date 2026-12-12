# Раунд 4, поток testing-map: Koto.Testing, карта домена, KOTO005/KOTO008, эталон Shop

Ветка `fix/rv4-testing-map` от `fix/review-2026-12` (`f4ab684`). Бриф:
`/Users/ivan/source/koto/docs/koto-review-2026-12/fix4-briefs/testing-map.md`. Ничего не запушено, версия не менялась
(0.5.0-preview.10).

## Что сделано

| Пункт брифа | Итог | Где проверено |
|---|---|---|
| 1. Решение 3a: удалить `FakeRepository` | **Сделано.** `FakeRepository<TAgg, TId>` удалён. `CancelOrderTests` работает на `InMemoryOrders : InMemoryRepository<Order, OrderId>` над `InMemoryUnitOfWork`: у каждого шага своя единица работы, как у запроса; тест фиксирует и читает результат через другую единицу работы. Репозитории Shop в памяти (`InMemoryOrders`, `InMemoryCustomers`) вынесены в `Shop.Tests/InMemoryShop.cs`, общий файл для теста хендлера и сценария. Новые регионы `snippet:in-memory-repository` и `snippet:handler-test` показаны в README Koto.Testing вместо раздела «A handler with fakes». `ScenarioTests` (Meetups) переведён на `AddKotoInMemoryPersistence` + `AddTransactionBehavior()` | `Shop.Tests` 46/46, `Koto.Testing.Tests` |
| 2. probe4-transfer 7: `FakeIntegrationEventPublisher` в `Scenario` сохраняет событие отказанной команды | **Исправлено.** `InMemoryUnitOfWork` теперь сам транзакционный outbox, как единицы работы EF и Marten: реализует `IIntegrationEventOutbox` и `IIntegrationEventPublisher`. Событие ждёт коммита и попадает в `InMemoryStore.Published`. Откат, отказ обработчика доменного события и проигранная попытка после конфликта его отбрасывают. `AddKotoInMemoryPersistence()` регистрирует издателя (`TryAddScoped<IIntegrationEventPublisher>` → единица работы), поэтому сценарию фейк не нужен. `FakeIntegrationEventPublisher` удалён тем же правилом, что `FakeRepository` в решении 3a: у него нет единицы работы, и он сохраняет события отказа. Второй способ поймать событие не остаётся | `InMemoryPersistenceTests`: `A_refusal_of_a_domain_event_handler_leaves_the_store_as_it_was` — форма пробы: объявление опубликовано до отказа второго обработчика, `Published` пуст; `A_commit_runs_the_domain_event_handlers…` — событие одно; `Parallel_commands_…_repeated_after_a_conflict…` — 20 команд, до 50 попыток, ровно 20 событий; `An_integration_event_waits_for_the_commit_and_a_rollback_drops_it`; `The_in_memory_persistence_publishes_through_its_unit_of_work`; `ShopScenarioTests` — отказ повторной отмены ничего не публикует |
| 3. probe4-a Н1: числа правил на сущности | **Сделано.** Публичные `const`/`static readonly` поля с `<summary>` видны у сущностей и у фактов/сервисов (раздел «Domain services and facts»), а не только у агрегатов и VO. Строка та же: «`LargeFrom` = 100 — …» под строкой типа. Смена числа на сущности меняет карту | `DomainMapReactionsTests.An_entity_inside_an_aggregate_has_its_rules_on_the_map` (`Receipt.LargeFrom`), `Facts_show_…` (`TransferLimit.UsualPerDay`) |
| 4. review4-core Н4-2: порядок обработчиков | **Сделано: источник правды — рантайм.** Карта сортирует обработчики события по `FullName` ординально (`StringComparer.Ordinal`), как `AddKotoApplication` их регистрирует и как `GetServices` их отдаёт. Почему так, а не наоборот. Рантайм — это то, что исполняется на проде, и ADR-040 уже фиксирует порядок «по имени» регистрации. `FullName` однозначен, а короткое имя может совпасть у двух обработчиков из разных пространств. Наконец, менять рантайм значит менять поведение работающих сервисов, и это файл чужого потока (`Koto.Application`). Попутно: прежний `orderby type.Name` в карте сравнивал строки с учётом культуры | `DomainMapReactionsTests.The_handlers_of_an_event_are_listed_in_the_order_they_run` сверяет строку «handled by» с порядком регистраций `AddKotoApplication`. Фикстура: `Points.Application.Statements.AddToTheStatement` — первый по короткому имени, последний по полному. В карте Shop теперь `FreeTheOrderSlot`, `AnnounceTheCancellation`: это ровно рантайм-порядок из `R4OrderProbe` |
| 4. review4-core Н4-1: обработчик базового события | **Карта больше не показывает того, чего рантайм не делает.** Обработчики события в карте — только с точным типом (`IDomainEventHandler<TEvent>`, где `TEvent` — тип события). `IDomainEventHandler<DomainEvent>` не стоит ни у одного события и не попадает в цепочки «In the same transaction». Что делать с такими обработчиками в рантайме и на старте, решает владелец, см. развилку 1 | `DomainMapReactionsTests.A_handler_of_the_base_event_is_not_shown_at_any_event_because_it_never_runs` (фикстура `AuditEveryEvent : IDomainEventHandler<DomainEvent>`) |
| 5. review4-runtime 4: KOTO008 на «репозиторий + контекст read-модели» | **Исправлено.** Свой контекст команды теперь — `KotoDbContext` или контекст, до которого доходит её репозиторий, а не «первый по порядку параметров». Хранилище Koto (`IRepository<,>`, `IEventSourcedRepository<,>`, `IUnitOfWork` или порт на их основе), чей контекст не виден в проекте (пакетный репозиторий, реализация в другом проекте), считается своим соединением: любой обычный `DbContext` рядом с ним — второе соединение. Попутно исправлен review4-core Н4-9 F7: в `(IReports reports, ShopDb db)` виновником теперь назван `Reports`, а не `ShopDb`. Ограничение «порт без хранилища Koto из соседнего проекта не виден» (принятая развилка) осталось | `HandlerDependencyTests.A_context_next_to_the_command_s_repository_is_a_second_connection` (4 формы: пакетный репозиторий, порт без реализации, `IUnitOfWork`, read-модель первой) и `The_command_s_own_context_next_to_its_repository_is_no_second_connection`. Прежние тесты KOTO008 зелёные. `dotnet build Koto.slnx` (анализаторы проверяют сам репозиторий) — 0 предупреждений |
| 5. review4-core Н4-8: VO из БД в EF-конвертере без KOTO005 | **Рецепт без нового API.** Конвертер — дерево выражений: инструкция в нём не помещается, а `?:` с `throw` дерево не принимает. Значит, восстановление — отдельный метод, который проверяет результат, а конвертер его вызывает. У KOTO005 внутри `Expression<…>` теперь своя подсказка с этим рецептом вместо бесполезного «keep the result in a variable». Текст README EF Core и скилла — ниже. Вариант с API — развилка 2 | `UncheckedValueTests.In_an_expression_tree_the_hint_is_a_method_that_restores_the_value`, `A_method_that_restores_the_value_from_a_column_passes` |

Проверки: `dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок; `python3 scripts/sync-snippets.py --check` — чисто;
`dotnet test Koto.slnx` — см. «Прогон» в конце. `python3 scripts/check-skill-names.py` **падает**, но только на трёх
строках скилла с удалёнными `FakeRepository` и `FakeIntegrationEventPublisher`. Скилл правит интегратор, замена ниже в
«Что поменять в скилле». После неё проверка проходит.

## Ломающие изменения

**Koto.Testing — `FakeRepository<TAgg, TId>` is removed.** It had no unit of work, so domain event handlers never ran
and nothing was committed. Derive the repository from `InMemoryRepository<TAgg, TId>` over an `InMemoryUnitOfWork`; its
own queries use `Where`.

```csharp
// Before
sealed class FakeOrders : FakeRepository<Order, OrderId>, IOrderRepository
{
    public Task<bool> HasOpenOrdersAsync(CustomerId customer, CancellationToken ct) =>
        Task.FromResult(All.Any(order => order.CustomerId == customer && !order.IsCancelled));
}

var orders = new FakeOrders();
orders.Add(order);
var result = await new CancelOrderHandler(orders, clock).HandleAsync(command);
order.IsCancelled.Should().BeTrue();

// After
sealed class InMemoryOrders(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Order, OrderId>(unitOfWork), IOrderRepository
{
    public Task<bool> HasOpenOrdersAsync(CustomerId customer, CancellationToken ct) =>
        Task.FromResult(Where(order => order.CustomerId == customer && !order.IsCancelled).Any());
}

var store = new InMemoryStore();
var placing = new InMemoryUnitOfWork(store);
new InMemoryOrders(placing).Add(order);
await placing.CommitAsync();

var request = new InMemoryUnitOfWork(store);
var result = await new CancelOrderHandler(new InMemoryOrders(request), clock).HandleAsync(command);
await request.CommitAsync();
(await new InMemoryOrders(new InMemoryUnitOfWork(store)).GetByIdAsync(order.Id))!.IsCancelled.Should().BeTrue();
```

In a DI container: `services.AddKotoInMemoryPersistence().AddScoped<IOrderRepository, InMemoryOrders>()` and
`AddTransactionBehavior()`.

**Koto.Testing — `FakeIntegrationEventPublisher` is removed.** It kept the integration events of refused commands. The
in-memory unit of work is now the outbox: `AddKotoInMemoryPersistence()` registers it as `IIntegrationEventPublisher`,
and the events that left with a commit are in `InMemoryStore.Published`.

```csharp
// Before
var published = new FakeIntegrationEventPublisher();
services.AddKotoInMemoryPersistence().AddSingleton<IIntegrationEventPublisher>(published);
// …
published.GetPublishedEvent<OrderCancelledIntegrationEvent>().OrderId.Should().Be(order);

// After
var store = new InMemoryStore();
services.AddSingleton(store).AddKotoInMemoryPersistence();   // or provider.GetRequiredService<InMemoryStore>()
// …
store.Published.OfType<OrderCancelledIntegrationEvent>().Single().OrderId.Should().Be(order);
```

A unit test of a domain event handler passes the unit of work as the publisher:
`new AnnounceTheCancellation(unitOfWork, clock)`, then `await unitOfWork.CommitAsync()` and read `unitOfWork.Store.Published`.

**Koto.Testing — domain map.** The handlers of an event are listed in the order they run (by full name), and only
those of the event's own type. Entities and facts show their numbers. Run the tests once and commit the rewritten
`docs/domain-map.md`.

**Koto.Domain (analyzers) — KOTO008** now warns on a `DbContext` that is not a `KotoDbContext` next to a repository or
an `IUnitOfWork` whose context is not in the project. That context is a read model's second connection. Read through
the command's own context or the repository instead:

```csharp
// Before: no warning
public sealed class ShipHandler(IRepository<Order, OrderId> orders, ReportsDb reports) : ICommandHandler<Ship> { … }

// After: KOTO008 on `reports`; read inside the command through the command's context
public sealed class ShipHandler(IRepository<Order, OrderId> orders, ShopDb db) : ICommandHandler<Ship> { … }   // ShopDb : KotoDbContext
```

## Что поменять в скилле (`skills/koto/**`, интегратору)

- `references/dotnet-service.md:46`, ячейка `.Fakes`: `` `FakeRepository<,>`, `FakeIntegrationEventPublisher`, `` →
  убрать. Должно остаться `` `InMemoryRepository<,>`, `InMemoryUnitOfWork`, `InMemoryStore`, `AddKotoInMemoryPersistence` ``.
- `references/dotnet-service.md:293`: строку `private sealed class FakeOrders : FakeRepository<Order, OrderId>, IOrderRepository { /* the interface's own queries */ }` заменить на:

  ```csharp
  internal sealed class InMemoryOrders(InMemoryUnitOfWork unitOfWork) : InMemoryRepository<Order, OrderId>(unitOfWork), IOrderRepository
  {
      // the interface's own queries read through Where(order => …)
  }
  ```

  Рядом одна строка: «A handler test commits like the transaction would: `new InMemoryUnitOfWork(store)` per step, then
  `CommitAsync()`, and reads the result through another unit of work (`samples/Shop/Shop.Tests/CancelOrderTests.cs`).
  Integration events leave with the commit into `store.Published`; a refused command publishes nothing.»
- `references/workflow.md:31`: `` `FakeRepository`, in-memory persistence `` → `` in-memory persistence (`InMemoryRepository`, `InMemoryStore.Published`) ``.
- Строка про карту, где скилл велит читать её первой: «The map shows the handlers of an event in the order they run,
  and only handlers of the event's own type: Koto never calls an `IDomainEventHandler<DomainEvent>` (or of any base
  type)». Это правда при любом исходе развилки 1: точный тип вызывается всегда.
- Строка про числа: «A number a rule uses is a public `const`/`static readonly` with a `<summary>` on the type that
  owns the rule — an aggregate, an entity, a value object or a fact; the map shows it there.»
- Рецепт VO из БД (в раздел EF Core / persistence):

  ```csharp
  // An EF Core converter is an expression tree: restore the value in a method that checks the result.
  builder.Property(c => c.Email).HasConversion(email => email.Value, value => RestoreEmail(value));

  // The column was valid when it was written; a value that no longer parses is broken data, not a refusal.
  private static Email RestoreEmail(string value)
  {
      var email = Email.Create(value);
      return email.IsSuccess ? email.Value : throw new InvalidOperationException($"Stored email '{value}' is not valid.");
  }
  ```

## Тексты для чужих файлов

- **`src/Koto.Infrastructure.EFCore/README.md`** (раздел про модель / конвертеры): тот же рецепт, что в скилле, и
  абзац: «KOTO005 reports `Email.Create(v).Value` inside `HasConversion`: a converter is an expression tree, so a
  statement that checks the result does not fit. Restore the value in a static method that checks it and throws on
  broken data; the converter calls the method.»
- **`src/Koto.Domain/README.md#analyzers`** (ссылка из диагностик):
  - к KOTO005: «Inside an expression tree (an EF Core converter, a query) the message tells you to move the read into
    a method that checks the result.»
  - к KOTO008: «The command's own context is the `KotoDbContext` (or the one its repository takes). Next to a
    repository or `IUnitOfWork` whose context lives in another project, any other `DbContext` is a second connection.»
- **`docs/migrations/0.4-to-0.5.md`**, раздел «From 0.5.0-preview.9 to preview.10», таблица Koto.Testing: две строки
  из «Ломающих изменений» выше (`FakeRepository` → `InMemoryRepository` над `InMemoryUnitOfWork`;
  `FakeIntegrationEventPublisher` → `InMemoryStore.Published`). Плюс строка про KOTO008 и про карту (порядок, точный
  тип, числа сущностей; перезаписать `docs/domain-map.md`). Нынешние строки 1083–1084 и 1644 про `FakeRepository`
  (not sealed) и `GetPublishedEvents<T>` устарели: заменить на новые или удалить.
- **`src/Directory.Build.props`, `PackageReleaseNotes`**: «Koto.Testing: FakeRepository and FakeIntegrationEventPublisher
  removed — InMemoryRepository over InMemoryUnitOfWork, which is also the outbox (InMemoryStore.Published); domain map:
  handlers in run order, exact event type, numbers of entities. Analyzers: KOTO008 sees a read model's DbContext next to
  a repository; KOTO005 in an expression tree points to a restoring method.»
- **`PLAN.md`**: строка истории раунда 4 с теми же пунктами.
- **`CLAUDE.md`** не затронут.

## Развилки для владельца

1. **Обработчик базового события (`IDomainEventHandler<DomainEvent>`, `IDomainEventHandler<OrderEvent>`).** Сейчас
   рантайм его не вызывает (MS DI не знает вариантности), старт молчит, карта после этого потока тоже молчит.
   - **(а) Рантайм вызывает по контравариантности.** `DomainEventDispatcher` собирает обработчики точного типа и всех
     его базовых типов и интерфейсов. Нужен порядок между ними: например, сначала точный тип, внутри — по `FullName`.
     Карта вернёт `IsAssignableFrom` с тем же порядком. Плюс: журнал аудита и «любое событие заказа» работают как
     ожидают. Минус: обработчик базового типа незаметно встаёт в транзакцию каждой команды, а `[NoHandler]` на событии
     теряет смысл.
   - **(б) Старт запрещает обработчики неконкретных событий.** `DomainEventHandlersCheck` бросает ошибку: «`AuditEveryEvent`
     handles `DomainEvent`, which no event is: Koto calls the handlers of an event's own type». Карта остаётся как в
     этом потоке. Плюс: ровно одна дорога, ошибка видна до первой команды. Минус: журнал всех событий пишется
     отдельным обработчиком на каждое событие или через базовый класс обработчика.

   Оба варианта — код `Koto.Application` (не мой поток). Карта к (б) уже готова; к (а) нужно поменять одну строку в
   `Behavior.EventHandlersOf`.
2. **API для восстановления VO из БД.** Рецепт выше работает без нового API, но на каждый VO нужен метод из пяти строк.
   Вариант: метод в `Koto.Domain`, например `Result<T>.OrThrow()`, который бросает `InvalidOperationException` с кодами
   ошибок. С ним конвертер становится однострочным (`v => Email.Create(v).OrThrow()`). Минусы: это второй способ
   прочитать значение рядом с `.Value`, и его будут звать в хендлерах вместо проверки. KOTO005 придётся запрещать
   `OrThrow` вне деревьев выражений и `Koto.Infrastructure.*`. Я бы оставил рецепт без API.

## Расхождения

- `check-skill-names.py` красный до правки скилла интегратором (три строки, см. выше).
- Карта Shop изменилась: обработчики `OrderCancelledDomainEvent` идут в порядке рантайма (`FreeTheOrderSlot`, затем
  `AnnounceTheCancellation`). Значит, освобождение места у клиента выполняется раньше объявления. Так было и раньше,
  просто карта это скрывала.
- `Shop.Api` держит своё хранилище в памяти (`InMemoryStorage.cs`, с собственным outbox). На `AddKotoInMemoryPersistence`
  не переведено: приложение не должно зависеть от `Koto.Testing`.
- KOTO008 не знает `Marten.IQuerySession` (review4-core Н4-9). В бриф не входит и рантаймом не подтверждено, не трогал.

## Чужие файлы

- `tests/Fixtures/Points/*` — фикстура только `Koto.Testing.Tests`: число на сущности `Receipt.LargeFrom` и факте
  `TransferLimit.UsualPerDay`, обработчик базового события `AuditEveryEvent`, обработчик
  `Points.Application.Statements.AddToTheStatement` в другом пространстве имён (новый файл `Statements.cs`).
- `tests/Koto.Testing.Tests/*`, `tests/Koto.Analyzers.Tests/*` — тесты своих пакетов; `FakesTests.cs` удалён вместе
  с фейками.
- `skills/**`, `docs/migrations/**`, `PLAN.md`, `CLAUDE.md`, `src/Directory.Build.props`, README других пакетов — не
  тронуты, тексты выше.

## Что удалено

Строки `.cs` в `src/Koto.Testing` + `src/Koto.Analyzers`: 4 445 → 4 494 (+49). Минус 73 строки — два фейка.
Плюс ~45 — outbox в `InMemoryUnitOfWork`: поле, `Enqueue`/`PublishAsync`, `Published`, документация. Плюс ~70 —
KOTO008 (свой контекст, хранилище Koto) и третья форма сообщения KOTO005. Плюс ~5 — карта.

## Прогон

`dotnet test Koto.slnx` целиком: 17 проектов, **1099 прошли, 0 упали**, 1 пропущен (пропуск был и до потока, в
`Koto.Testing.Tests`). Число то же, что на базе `f4ab684`: удалены 8 тестов фейков (`FakesTests`), добавлены 8 новых (2 — хранилище в
памяти, 2 — карта, 4 — анализаторы; остальные проверки дописаны в существующие тесты). Контейнеры Testcontainers моего прогона убраны (Ryuk).
`dotnet build Koto.slnx` — 0 предупреждений; `sync-snippets --check` — чисто; `check-skill-names.py` — красный до
правки скилла (см. выше).
