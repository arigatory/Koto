# ADR-030: Одна дорога событий через outbox, конкуренция в Marten, трансляторы с выводимым EventId

**Статус:** ✅ Принято · **Ревизовано ADR-040 (§3.1, §3.4, §3.5, §6) и ADR-042 (2026-12-11)**  
**Дата:** 2026-12-10  
**Дополняет:** ADR-013 (transactional outbox), ADR-022 (доменные события вне хендлеров), ADR-024 (bootstrap Wolverine),
ADR-025 (MartenUnitOfWork). **Пересматривает:** ADR-022 в части «`PublishDomainEventsFromEntityFrameworkCore` остаётся
полезной внутри хендлеров». **Связан с:** ADR-029 (повтор при конфликте, `general.aggregate.conflict`).
**Ревизия 2026-12-10:** хендлер под транзакцией Wolverine публикует события через скрейпер Koto (§6); `OccurredAt`
интеграционного события задаёт транслятор, а не базовый класс (§3.4).
**Ревизия 2026-12-11:** outbox Wolverine новый на каждый коммит, откат забывает конверты; события event-sourced
агрегатов не требуют маршрута; доменные события с VO переживают очередь (§7; ADR-035, ADR-036).


> **Ревизия ADR-040/042.** §3.2 (интеграционные события едут с коммитом единицы работы, откат их сбрасывает) не
> меняется. Ревизовано: доменные события не идут через outbox (§3.1) — их раздаёт единица работы синхронным обработчикам
> в транзакции команды; трансляторы `DomainEventTranslator<,>` с выводимым `EventId` удалены (§3.4) — интеграционное
> событие публикует обработчик доменного события; стартовая проверка маршрутов `DomainEventRoutesCheck` (§3.5) заменена
> проверкой `DomainEventHandlersCheck` в `Koto.Application` (`[NotPublished]` → `[NoHandler]`); скрейпер Koto для
> хендлеров под транзакцией Wolverine (§6) удалён — хендлеры Wolverine не трогают хранилище (ADR-042).
---

## 1. Контекст

Ревью 0.5.0-preview.9 (2026-12, `docs/koto-review-2026-12`) проверило обещания outbox пробами на Postgres:

1. **B1. Двойная доставка.** `UseKotoDurableOutbox` включал скрейпинг Wolverine
   (`PublishDomainEventsFromEntityFrameworkCore`), а `EfCoreUnitOfWork` сам кладёт те же события в outbox. Скрейперы
   Wolverine запускаются внутри `EfCoreEnvelopeTransaction.CommitAsync`, то есть и в `SaveChangesAndFlushMessagesAsync`
   нашего unit of work. Итог: в Wolverine-хендлере каждое событие доставлялось дважды.
2. **B2. Интеграционное событие уходит при откате.** `WolverineIntegrationEventPublisher` был голым
   `IMessageBus.PublishAsync`, не связанным с транзакцией. Команда откатилась, а другие сервисы узнали о ней.
   У Marten интеграции с Wolverine не было вовсе.
3. **B3 (Marten).** `MartenEventSourcedRepository` дописывал события без ожидаемой версии: два параллельных списания
   с одного счёта прошли оба, баланс −4.
4. **I9 / probe-b I5.** `IntegrationEvent.EventId` случайный: транслятор доменного события, запущенный повторно
   (ретрай, упавший узел), выпускает «новое» событие, и дедупликация получателя его пропускает.
5. **probe-b I2, I3.** Для in-process подписчиков без Kafka нет дороги: durable local queues и политику ретраев
   агент угадывал сам, первое исключение отправляло сообщение в dead letter.
6. **probe-b I4.** Транслятор, названный не `*Handler`, терял все события: Wolverine пишет только `info: No routes`.
7. **I13, probe-b I7, M2.** `AutoCreate.All` по умолчанию, нет рекомендаций по режиму демона и длинным потокам,
   не описаны восстановление после падения узла и схема `wolverine`.

---

## 2. Требования

| Категория | Требование |
|---|---|
| Надёжность | Доменное событие доставляется in-process обработчику ровно один раз на любом пути коммита: диспетчер с `TransactionBehavior`, Wolverine-хендлер с `IUnitOfWork.CommitAsync`, Wolverine-хендлер под транзакционным middleware |
| Надёжность | Интеграционное событие уходит только вместе с коммитом; при откате не уходит. Без единицы работы — понятное исключение |
| Надёжность | Два изменения одного загруженного event-sourced агрегата не выигрывают оба: второй коммит — конфликт, который распознаёт повтор из ADR-029 |
| Надёжность | Повтор транслятора даёт то же интеграционное событие (тот же `EventId`) |
| Обратная связь | Доменное событие, которому некуда идти, — ошибка старта, а не строка `info` |
| Простота | Одна дорога на действие: один механизм публикации, одна политика ретраев для Kafka и in-process |

---

## 3. Решение

### 3.1. Доменные события: только unit of work

`UseKotoDurableOutbox` больше не включает скрейпинг. Публикует только `EfCoreUnitOfWork.CommitAsync` — в транзакции
коммита, где бы он ни вызывался. Стартовая проверка (см. 3.5) останавливает хост, если скрейпинг включили вручную.
*(Ревизия: когда транзакцию коммитит Wolverine, а не `IUnitOfWork`, события в тот же outbox кладёт скрейпер Koto — §6.)*

Почему не наоборот (оставить скрейпинг, убрать публикацию из UoW): скрейперы работают только в Wolverine
(транзакционный middleware или `IDbContextOutbox.SaveChangesAndFlushMessagesAsync`), а путь
`ICqrsDispatcher → TransactionBehavior → IUnitOfWork` — главный путь Koto (HTTP). Единица работы Koto есть на всех путях,
скрейпер — не на всех.

### 3.2. Интеграционные события едут с коммитом

Новый порт `IIntegrationEventOutbox` (Koto.Application): единица работы, которая умеет нести интеграционные события.
`WolverineIntegrationEventPublisher` больше не обращается к шине: он отдаёт событие `IUnitOfWork` текущего scope.

```mermaid
graph LR
  H[Хендлер] -->|PublishAsync| P[WolverineIntegrationEventPublisher]
  P -->|Enqueue| U[EfCoreUnitOfWork / MartenUnitOfWork]
  U -->|CommitAsync: outbox в транзакции| DB[(Postgres)]
  DB -->|после коммита| W[Wolverine → Kafka / local]
  U -.->|RollbackAsync: очистить| X[событие не уходит]
```

- `EfCoreUnitOfWork` публикует их в `IDbContextOutbox` вместе с доменными событиями.
- `MartenUnitOfWork` — в `IMartenOutbox`, зачисляя (`Enroll`) свою сессию: конверты пишутся в транзакции
  `SaveChanges`, отправляются после неё. Для этого `AddKotoMarten` вызывает `IntegrateWithWolverine()` и включает
  durable-отправку; сервис без Wolverine использует `AddKotoMartenWithoutOutbox` (как `AddKotoEFCoreWithoutOutbox`).
  Marten-сервис не вызывает `UseKotoDurableOutbox`: Wolverine не принимает два основных хранилища сообщений.
- Нет `IUnitOfWork` или он не реализует порт → `InvalidOperationException` с подсказкой. Событие, опубликованное
  в scope, который так и не закоммитился, пропадает вместе со scope — как несохранённое изменение агрегата.
  Wolverine-хендлеру без базы подсказка предлагает каскадное сообщение (возврат события из хендлера).

Доменные события event-sourced агрегатов не публикуются: это их хранимый поток. Реакция на них — интеграционное
событие из команды или подписка Marten (`PublishEventsToWolverine`); готовой обвязки Koto пока нет.

### 3.3. Оптимистичная конкуренция в Marten

- `EventSourcedAggregateRoot.Version` — число сохранённых событий: 0 у нового, длина потока после `Reconstitute`,
  `ClearUncommittedEvents` (после коммита) сдвигает её на число сохранённых событий.
- `Append`: при `Version == 0` — `StartStream<TAgg>` (второй поток с тем же id — конфликт), иначе
  `Events.Append(id, Version + n, events)`.
- Конфликт Marten (`JasperFx.ConcurrencyException`, `ExistingStreamIdCollisionException`) превращается в BCL
  `System.Data.DBConcurrencyException` (исходное исключение — `InnerException`) в `MartenUnitOfWork.CommitAsync` и
  `SaveAsync`. **Контракт с ADR-029:** `TransactionBehavior` распознаёт `DBConcurrencyException` в цепочке
  `InnerException` как конфликт, повторяет команду в новом scope и после исчерпания отвечает
  `general.aggregate.conflict` (409). Koto.Application не ссылается ни на EF, ни на Marten; общий тип из BCL избавляет
  от отдельного типа исключения Koto.
- `FetchForWriting` не используется: репозиторий уже восстанавливает агрегат сам, а версия, хранимая в агрегате,
  работает и для сценария «загрузил в одном scope — сохранил в другом».

### 3.4. Трансляторы с выводимым `EventId`

`DomainEventTranslator<TDomainEvent, TIntegrationEvent>` (Koto.Messaging.Wolverine) — `IWolverineHandler`, поэтому
Wolverine находит его при любом имени. Метод `Handle` вызывает `Translate` и проставляет:

- `EventId` = UUID версии 5 (SHA-1) от `EventId` доменного события и полного имени типа интеграционного события —
  один и тот же при повторе, разный для двух интеграционных событий одного доменного;
- `OccurredAt` = время доменного события (факт случился тогда, а не при трансляции): обе копии равны.
  *(Ревизия: у `DomainEvent` больше нет `OccurredAt` (ADR-034 §3.8). `IntegrationEvent.OccurredAt` — `required`, его
  задаёт сам `Translate` из данных доменного события, например `{ OccurredAt = placed.PlacedAt }`; базовый класс
  транслятора проставляет только `EventId`.)*

`EventId` по-прежнему можно задать явно (поток app-api-domain меняет базовые `DomainEvent`/`IntegrationEvent`).

### 3.5. Стартовая проверка маршрутов и `[NotPublished]`

`UseKotoDurableOutbox` регистрирует `IHostedLifecycleService`, который в `StartedAsync` (когда граф хендлеров
Wolverine собран) проверяет:

- каждое конкретное `IDomainEvent` из сборок агрегатов (`IHasDomainEvents`), замапленных DbContext-ами сервиса,
  имеет маршрут (`IWolverineRuntime.RoutingFor(type).Routes`) или помечено `[NotPublished]`;
- помеченное `[NotPublished]` событие не имеет обработчика (метка спрятала бы его);
- скрейпинг Wolverine не включён (`IDomainEventScraper`, кроме служебного `OutgoingDomainEventsScraper`).
  *(Ревизия: проверка ищет именно `DomainEventScraper<,>`, который регистрирует
  `PublishDomainEventsFromEntityFrameworkCore`; скрейпер Koto из §6 её проходит.)*
- *(Ревизия 2026-12-11, §7: событие, которое по IL создают только event-sourced агрегаты, маршрута не требует.)*

Нарушение — исключение со списком и действием («добавь хендлер или пометь `[NotPublished]`»). `[NotPublished]`
лежит в Koto.Domain: это видимая в коде пометка «на это событие в сервисе никто не реагирует», её может показать карта
домена. `EfCoreUnitOfWork` такие события не публикует.

### 3.6. In-process обмен

`UseKotoInProcessMessaging(params Assembly[])`: discovery, `UseDurableLocalQueues()`, `CorrelationIdMiddleware` и
политика ретраев (200 мс/1 с/3 с inline → 10/30/60 с отложенно → dead letter). `UseKotoKafka` вызывает его же, поэтому
политика одна. Повторный вызов не дублирует middleware и правила.

### 3.7. Значения по умолчанию Marten и эксплуатация

- ~~`AutoCreate.CreateOrUpdate` вместо `All` в любом окружении~~ — ревизовано 2026-12-11 (решение владельца 4
  раунда 3, review3-runtime I13), см. §8.
- README: `DaemonMode.HotCold` при нескольких репликах; длинные потоки — inline-снапшот для чтения, агрегат для
  записи грузится через репозиторий (нужна версия).
- README Koto.Messaging.Wolverine.Postgres: таблицы в схеме `wolverine`, восстановление после падения узла
  (`StaleNodeTimeout`, `StaleNodeEjectionThreshold`, `HealthCheckPollingTime`; в тесте `kill -9` ≈80 с).

### Аргументация

| Критерий | Обоснование |
|---|---|
| Одна дорога | Публикация доменных и интеграционных событий — только `IUnitOfWork.CommitAsync`; ретраи — одна политика |
| Безопасно по умолчанию | Outbox, версия, проверка маршрутов включены без вызовов; отказ от гарантии виден (`[NotPublished]`, `…WithoutOutbox`) |
| Сенсор вместо инструкции | Двойной скрейпинг, событие без обработчика, метка на обработанном событии — ошибка старта |

#### Последствия

**✅ Положительные:**
- Тесты считают доставки: ровно одна на каждом пути, ноль при откате (`ExactlyOnceDeliveryTests`, `MartenWithWolverineTests`).
- Параллельные изменения event-sourced агрегата больше не теряются (`OptimisticConcurrencyTests`).
- Повтор транслятора склеивается у получателя по `EventId`.

**⚠️ Негативные:**
- Ломающие изменения: `AddKotoMarten` требует Wolverine (иначе `AddKotoMartenWithoutOutbox`), публикация вне единицы
  работы бросает, домен с необработанными событиями не стартует до пометки `[NotPublished]`.
- Проверка маршрутов видит только EF-агрегаты; если в одной сборке живут и EF-, и event-sourced агрегаты, события
  последних тоже потребуют обработчика или метки.
- ~~Хендлер, который полагался на `AutoApplyTransactions` без вызова `CommitAsync`, больше не публикует доменные события
  (скрейпинга нет); поток ef-consistency делает такой `SaveChanges` с неотправленными событиями ошибкой.~~
  Снято ревизией (§6): такой хендлер публикует их через скрейпер Koto.

**↗️ Зависимости:**
- `WolverineFx.Marten` 6.66.1 в Koto.EventSourcing.Marten (вместо прямого `WolverineFx`).
- ADR-029: распознавание `DBConcurrencyException` в `TransactionBehavior`.

---

### 4. Альтернативы

| Вариант | Плюсы | Минусы | Почему отклонен |
|---|---|---|---|
| Оставить скрейпинг, UoW не публикует внутри Wolverine-хендлера | Родной механизм Wolverine | Два механизма; UoW должен знать, где он вызван; путь `TransactionBehavior` скрейпер не покрывает | Две дороги |
| Публикатор пишет в `IDbContextOutbox`/`IMartenOutbox` напрямую | Без нового порта | Koto.Messaging.Wolverine зависел бы от EF и Marten; два публикатора | Порт в Application дешевле |
| Своё исключение `KotoConcurrencyException` | Говорящее имя | Новый тип в Application, который нужен и EF, и Marten, и behavior; коллизия параллельных потоков | BCL-тип уже есть |
| `FetchForWriting` в репозитории | Встроенная проверка Marten | Нужна сессия от загрузки до коммита; версия в агрегате проще и видна в домене | — |
| Проверка маршрутов в момент коммита | Видит ровно публикуемые типы | Ошибка в проде, а не на старте | Сенсор должен срабатывать раньше |

---

### 5. Риски

1. **Проверка маршрутов сканирует сборки целиком** — события, которые ни один EF-агрегат не поднимает, тоже требуют
   обработчика или метки.  
   *Меры:* сообщение называет тип и действие; метка `[NotPublished]` дешёвая.
2. **`UseDurableLocalQueues` в `UseKotoKafka`** — сервису с Kafka без хранилища сообщений durable-очереди не дают
   гарантий.  
   *Меры:* README требует `UseKotoDurableOutbox` или `AddKotoMarten` рядом.
3. **Восстановление после падения узла занимает десятки секунд.**  
   *Меры:* описано в README с настройками и тем, на что ставить алерты.

---

### 6. Ревизия 2026-12-10: хендлер под транзакцией Wolverine

**Контекст.** После ADR-029 (`AddKotoEFCore` больше не мешает `AutoApplyTransactions()`) остался путь без
`IUnitOfWork.CommitAsync`: Wolverine-хендлер под `opts.Policies.AutoApplyTransactions()` или `[Transactional]`, который
берёт `IRepository` и ничего не коммитит сам — сохраняет транзакционный middleware Wolverine. По §3.1 события такого
хендлера никто не публиковал, а `KotoDbContext` (ADR-029 §2.4) отказывался их потерять, и хендлер падал. Вернуть
`PublishDomainEventsFromEntityFrameworkCore` нельзя: это снова две дороги и двойная доставка (B1).

**Решение.** `AddKotoEFCore` регистрирует собственный `IDomainEventScraper` Koto — `KotoDomainEventScraper`
(`Koto.Infrastructure.EFCore/Consistency`). Wolverine вызывает скрейперы на своём коммите (`EfCoreEnvelopeTransaction`):

- если события уже забрал `EfCoreUnitOfWork` (флаг `DomainEventsTaken()` на `KotoDbContext`: хендлер вызвал
  `CommitAsync` или работает `TransactionBehavior`), скрейпер ничего не делает;
- иначе кладёт доменные события отслеживаемых агрегатов в outbox хендлера (`MessageContext`) и очищает их на
  агрегатах; события с `[NotPublished]` не публикуются.

`KotoDbContext.SaveChanges` внутри транзакции, которую коммитит Wolverine, при зарегистрированном скрейпере Koto
оставляет события на агрегатах (скрейпер заберёт их на коммите); вне транзакции или без скрейпера — прежнее исключение.

Это **не вторая дорога**: публикация по-прежнему одна — outbox в транзакции коммита, ровно одна доставка на событие.
От того, кто коммитит, зависит только то, кто кладёт события в outbox. Скрейпер Wolverine `DomainEventScraper<,>`
(`PublishDomainEventsFromEntityFrameworkCore`) по-прежнему останавливает старт (§3.5).

**Чем доказано.** `WolverineHostTests.A_wolverine_handler_under_AutoApplyTransactions_saves_the_aggregate_and_publishes_its_event`
(хост с `AutoApplyTransactions()` без строки скрейпинга), `ExactlyOnceDeliveryTests` (одна доставка на каждом пути).

**Интеграционные события в таком хендлере.** Очередь `IIntegrationEventPublisher` живёт на `KotoDbContext` scope (одна на
единицу работы), поэтому её отправляет тот, кто коммитит: `EfCoreUnitOfWork.CommitAsync` или скрейпер Koto при коммите
Wolverine. Событие уходит вместе с коммитом и отбрасывается откатом на обоих путях. Доказано
`ExactlyOnceDeliveryTests.An_integration_event_published_in_a_handler_that_wolverine_commits_leaves_once_with_the_commit`
(этот случай нашёл docs-integrator: до исправления событие пропадало молча).

### 7. Ревизия 2026-12-11: повтор в том же scope и дорога доменного события

Повторное ревью preview.10 (Б1, Б3, Б4, runtime N5, N7) поменяло три места этого решения; одна дорога публикации
(outbox в транзакции коммита) осталась.

- **Outbox на каждый коммит** ([ADR-035](ADR-035-command-transaction-and-repeat-in-scope.md)). Единица работы держит
  транзакцию БД всё время хендлера и создаёт свежий outbox Wolverine (`DbContextOutbox` / `MartenOutbox`) на каждый
  коммит; откат забывает его конверты. Раньше конверты проигравшей попытки оставались в scoped `MessageContext` и
  уходили со следующим коммитом того же scope (Б1). `SaveChanges` внутри явной транзакции с неотданными доменными
  событиями отказывается коммитить (`DomainEventsCommitGuard`), а не теряет их.
- **Проверка маршрутов (§3.5)** пропускает события, которые создают только event-sourced агрегаты (их Marten не
  публикует в Wolverine), если их не создаёт ни один EF-агрегат (runtime N7).
- **Обработчик доменного события** ([ADR-036](ADR-036-domain-event-road.md)). Изменение второго агрегата идёт через
  `DomainEventHandler<TEvent>`: команда через диспетчер, дедупликация по (обработчик, `EventId`), компенсация.
  Обработчик, который грузит агрегат и ничего не коммитит, останавливает старт. `UseKotoInProcessMessaging` настраивает
  сериализатор Wolverine (`DomainEventJson`), чтобы VO с приватным конструктором переживали durable-очередь.

### 8. Ревизия 2026-12-11: схема Marten по окружению (решение владельца 4 раунда 3)

Сервис без миграций падал не на старте, а на первом запросе (или менял схему в проде сам). Теперь:

- В `Development` и без окружения хоста (консоль, тест без хоста) — `AutoCreate.CreateOrUpdate`, как раньше.
- Вне `Development` — `AutoCreate.None` и `AssertDatabaseMatchesConfigurationOnStartup()`: несовпадение схемы
  останавливает старт со списком отличий (`Schema Validation … Failed! These changes detected`).
- Приложение, которое само владеет схемой, пишет одну строку:
  `services.AddKotoMarten(cs).ApplyAllDatabaseChangesOnStartup();` — `AddKotoMarten` и `AddKotoMartenWithoutOutbox`
  возвращают `MartenConfigurationExpression` (ломающее изменение типа результата).

Уточнения реализации:
- Окружение читается из регистрации `IHostEnvironment` (хост регистрирует её до `ConfigureServices`); флаги старта
  Marten внутренние, поэтому проверка включается публичным `AssertDatabaseMatchesConfigurationOnStartup()` при
  регистрации.
- Marten узнаёт типы событий при первом `Append`, поздно и для проверки, и для применения схемы: без этого таблиц
  событий нет ни в сверке, ни в `ApplyAll…`. Koto регистрирует события event-sourced агрегатов домена заранее
  (`KotoApplicationAssemblies.DomainAssemblies`, решение владельца 2).
- Таблицы конвертов Wolverine — инфраструктура Koto, как `koto.consumed_messages`: Wolverine создаёт их сам в любом
  окружении (`IntegrateWithWolverine(w => w.AutoCreate = CreateOrUpdate)`). Иначе `ApplyAllDatabaseChangesOnStartup()`
  их не создаёт, и хост падает на `wolverine_nodes`.
- Тестовый хост работает в `Development` (`WebApplicationFactory` по умолчанию); хост на `Host.CreateDefaultBuilder()`
  вызывает `.UseEnvironment(Environments.Development)`. Тесты: `tests/Koto.EventSourcing.Marten.Tests/SchemaOnStartupTests.cs`.

**Служебные таблицы библиотеки (решение владельца 2026-12-11).** Таблицы Wolverine (`wolverine_nodes`, входящие и
исходящие конверты, DLQ и прочие) и `koto.consumed_messages` одинаковы у всех сервисов и не зависят от домена, поэтому
создаются на старте хоста в любом окружении, а не во время запросов; миграциями управляется только схема домена.
Реализация: `UseKotoInProcessMessaging` регистрирует `LibraryTablesOnStart` — в `StartingAsync`, до любого `StartAsync`,
`IMessageStore.Admin.MigrateAsync(AutoCreate.CreateOrUpdate)`; `UseKotoDurableOutbox` явно задаёт
`AutoBuildMessageStorageOnStartup = CreateOrUpdate`; `AddPostgresProcessedMessageStore` регистрирует
`ProcessedMessageTableOnStart` (`CreateSchemaAsync` под advisory lock в `StartingAsync`), ленивое создание при первом
захвате удалено. `PostgresProcessedMessageStoreOptions.AutoCreateSchema = false` выключает создание: таблицу (DDL — в
remarks `PostgresProcessedMessageStore`) создают сами до старта, иначе каждый захват падает. Тесты:
`Koto.Messaging.Wolverine.Postgres.Tests/Startup/LibraryTablesOnStartTests` (EF Core, Production) и
`Koto.EventSourcing.Marten.Tests/SchemaOnStartupTests` (Marten вне Development: служебные таблицы есть, `mt_*` нет).

