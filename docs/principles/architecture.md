# Архитектура — Соглашения Koto

## Зависимости между пакетами

```
Koto.Domain
  └── Koto.Application
        ├── Koto.Validation
        ├── Koto.Infrastructure.EFCore
        ├── Koto.Infrastructure.Http
        ├── Koto.EventSourcing.Marten
        ├── Koto.Messaging.Wolverine
        └── Koto.Api.FastEndpoints

Koto.Observability  (независимый, подключается к хосту)
Koto.Testing        (зависит от Domain + Application, только для тестов)
```

Правило: **зависимости идут только вверх**. `Koto.Domain` не знает ни о чём ниже.

## Clean Architecture

Папки названы по предметной области, а не по виду класса: структура проекта «кричит» о том, чем занят сервис.

```
YourService/
  YourService.Domain/            → Koto.Domain и ничего больше
    Orders/
      Order.cs                   ← агрегат и его OrderId
      OrderLine.cs               ← value object
      OrderErrors.cs             ← все правила агрегата по именам
      OrderEvents.cs             ← что с ним происходило
    Customers/
      Customer.cs
      Email.cs
      CustomerErrors.cs

  YourService.Application/       → Koto.Application, Koto.Validation
    Orders/
      PlaceOrder.cs              ← сценарий в одном файле: команда, валидатор, хендлер
      CancelOrder.cs
      GetOrder.cs                ← запрос, DTO, хендлер
      IOrderRepository.cs        ← порт принадлежит слою, который им пользуется (ADR-005)
      OrderNotFound.cs           ← ошибка, которую может обнаружить только хендлер
    Customers/
      RegisterCustomer.cs
      ICustomerRepository.cs
    IntegrationEvents/
      OrderPlacedV1.cs

  YourService.Infrastructure/    → Koto.Infrastructure.EFCore, …
    Persistence/
      AppDbContext.cs
      OrderRepository.cs
      Configurations/OrderConfiguration.cs
    HttpClients/
      PaymentServiceHttpClient.cs

  YourService.Api/               → Koto.Api.FastEndpoints
    Endpoints/
      OrderEndpoints.cs

  YourService.Tests/             → Koto.Testing
    OrderTests.cs                ← правила как предложения
    ArchitectureTests.cs         ← слои, каталог ошибок, карта домена
  docs/domain-map.md             ← генерируется тестом из кода, руками не правится
```

Работающий пример этой раскладки — `samples/Shop`.

## Vertical Slice Architecture

```
YourService/
  Features/
    PlaceOrder/
      PlaceOrderCommand.cs
      PlaceOrderHandler.cs
      PlaceOrderEndpoint.cs
      PlaceOrderValidator.cs
      OrderPlacedDomainEvent.cs
      OrderPlacedIntegrationEvent.cs
    GetOrder/
      GetOrderQuery.cs
      GetOrderHandler.cs
      GetOrderEndpoint.cs
      OrderDto.cs
    CancelOrder/
      ...
  Domain/
    Orders/
      Order.cs            ← агрегат (shared между фичами)
      OrderErrors.cs
  Infrastructure/
    AppDbContext.cs
    OrderRepository.cs
```

**Выбор:** Vertical Slice лучше для больших команд и независимых фич. Clean Architecture лучше для сложного домена с богатой логикой. Koto building blocks работают одинаково в обоих случаях.

## Правила зависимостей в сервисе

- **Domain** — не знает об Application, Infrastructure, API. Чистый C# и `Koto.Domain`.
- **Application** — знает только о Domain. Никаких `using EntityFrameworkCore`, `using Kafka` и т.д.
- **Infrastructure** — реализует интерфейсы из Application. Знает об EF Core, Wolverine, HttpClient.
- **API** — знает об Application (диспатчит команды/запросы, принимает только `AppResult<T>`). Не знает об Infrastructure напрямую.

Первые два правила проверяются тестами в одну строку (`Koto.Testing.Architecture`):

```csharp
[Fact] public void The_domain_depends_on_nothing_but_Koto_Domain() =>
    Layers.DomainShouldBePure(typeof(Order).Assembly);

[Fact] public void The_use_cases_know_no_infrastructure() =>
    Layers.ShouldNotReference(typeof(PlaceOrderHandler).Assembly, Layers.Infrastructure);
```

Для Vertical Slice, где домен делит проект с остальным кодом, — `Layers.DomainNamespaceShouldBePure(assembly, "YourService.Domain")`.

## Поток данных

```
HTTP Request
  → FastEndpoints Endpoint (CommandEndpoint<TCommand, TResult>)
    → ICqrsDispatcher.SendAsync(command)             // behaviors: Logging → Validation → Transaction
      → CommandHandler (Application)
        → IRepository.GetByIdAsync (Application port)
          → EF Core Repository (Infrastructure impl)
        → aggregate.DoSomething()                     // Result<T>, Error из каталога
          → AddDomainEvent(new SomethingHappenedDomainEvent())
        → IRepository.Add(aggregate)
        → IUnitOfWork.CommitAsync()                   // TransactionBehavior: транзакция на весь хендлер
          → ChangeTheOther : IDomainEventHandler<SomethingHappened>   // второй агрегат, в той же транзакции;
                                                                      // отказ обработчика = отказ команды
          → AnnounceIt : IDomainEventHandler<SomethingHappened>
              → IIntegrationEventPublisher.PublishAsync(V1)           // в outbox, уходит с коммитом
                                                       // конфликт версии → откат всего, повтор в том же scope
      ← AppResult<T>                                   // Errors: EnrichedError (ForField / Enrich)
  ← 200 результат / 204; отказ — Envelope + статус по коду   // { success, result, errors[], correlationId, timestamp }

Outbox → Kafka → другие сервисы
  → IntegrationEventConsumerBase<SomethingHappenedV1>.ToCommandAsync(e)   // внешний вызов — здесь, до команды;
      → ICqrsDispatcher.SendAsync(command)                               // одна команда, отметка «обработано» в её транзакции
```

Одна дорога (ADR-042): коммитит только единица работы Koto — `TransactionBehavior`; коммит из хендлера во время
команды — исключение, команда, которая ничего не пишет, — запрос. Хендлер Wolverine и консьюмер отправляют команду и
хранилище не трогают; команда не отправляет команду (`NestedCommandException`, `KOTO006`). У интеграционного события
есть консьюмер в сервисе или топик, иначе старт падает.

Внешний вызов, исход которого надо сохранить (холд денег), — сага: команда записывает намерение и публикует
интеграционное событие; консьюмер зовёт внешнюю систему в `ToCommandAsync` с id намерения как ключом идемпотентности и
возвращает команду исхода; срок намерения закрывает задача по расписанию. Шаги границы HTTP — `CheckAsync` /
`AfterAsync` эндпоинта: один вызов без последствий для базы, не последовательность команд.
