# DDD Принципы Koto

> Главный принцип: **код домена — это спецификация.** Правило — одна строка, ошибка — именованный тип,
> тест — правило, записанное предложением. Эталон — `samples/Shop`; как писать такой код — в
> `skills/koto/references/domain-as-spec.md`.

## Агрегаты

- Агрегат — единственная точка изменения состояния для своего bounded context.
- Внешний код никогда не меняет внутренние сущности агрегата напрямую — только через методы агрегата.
- Агрегат должен быть **всегда валидным** (Always Valid Domain Model): невалидное состояние невозможно создать. Валидация происходит в фабричных методах и командах агрегата, не снаружи.
- Агрегат небольшой: охватывает только то, что должно изменяться вместе в одной транзакции.
- Ссылки между агрегатами — только через ID, не через объекты.

```csharp
// Правильно: изменение через метод агрегата, его ответ — ответ хендлера
return order.AddItem(productId, quantity);

// Неправильно: прямое изменение внутренней коллекции
order.Items.Add(new OrderItem(...));
```

## Доменные события

- Агрегат поднимает события через `AddDomainEvent(new SomethingHappenedDomainEvent(...))`; event-sourced агрегат (`EventSourcedAggregateRoot<TId>`, тоже в `Koto.Domain`) — через `RaiseEvent(...)`, который ещё и применяет событие к состоянию.
- Событие описывает **что произошло**, а не что нужно сделать. Имя — прошедшее время: `OrderPlaced`, `PaymentFailed`.
- Domain events — **внутренний** контракт сервиса. Никогда не публикуются напрямую в Kafka.
- Для межсервисного взаимодействия создаётся отдельный `IIntegrationEvent`.
- Событие — факт в словах домена; базовый `DomainEvent` добавляет только `EventId` и часов не читает. Если важен момент, он — поле события из `now` операции: `OrderCancelled(OrderId, string Reason, DateTimeOffset CancelledAt)`.
- Доменные события синхронные (ADR-040): `IUnitOfWork.CommitAsync` сохраняет, раздаёт события их `IDomainEventHandler<TEvent>` в той же транзакции (кругами, пока обработчики поднимают новые, не больше десяти) и коммитит один раз. Отказ обработчика — отказ команды. В outbox идут только интеграционные события: их публикует обработчик доменного события, они уходят с коммитом.
- Коммитит только единица работы Koto (ADR-042): хендлер Wolverine и консьюмер отправляют команду, команда не отправляет команду.
- Каждое доменное событие либо имеет `IDomainEventHandler<TEvent>`, либо помечено `[NoHandler]` (наследуется: у event-sourced агрегата — одна пометка на базовый тип его событий) — иначе сервис не стартует.

## Value Objects

Два подхода, оба допустимы:

**1. record (простой VO — предпочтительный)**
```csharp
public sealed record Email
{
    private Email(string address) => Address = address;

    public string Address { get; }

    public string Domain => Address.Split('@')[^1];

    /// <summary>The shop's own people write from the shop's domain.</summary>
    public bool BelongsToStaff => Domain == "shop.example";

    public static Result<Email> Create(string address)
    {
        if (!address.Contains('@')) return new EmailIsMalformed();

        return new Email(address.Trim().ToLowerInvariant());
    }
}
```

Фабрика — это разбор: она отображает все строки в допустимые `Email` либо в причину, по которой строка им не
является. Пустая строка — просто не почта. Ошибки «значение обязательно» у value object нет и быть не может:
нужна ли почта, зависит не от почты, а от того, кому она нужна. Агрегат говорит об этом ненулевым параметром
(`Customer.Register(Email email)`), запрос — типом поля (`string Email` обязателен, `string? Phone` нет; строгая
привязка отвечает `general.value.is-required`). Хендлер разбирает нужное ему значение один раз и привязывает отказ к
полю (`email.Errors.ForField(nameof(command.Email))`).

То, что можно узнать из самого значения (`Domain`, `BelongsToStaff`), живёт в его типе — правило читается как фраза:
`if (email.BelongsToStaff) return new StaffCannotRegisterAsCustomers();`. Число, которым пользуется правило, —
именованная константа с `<summary>` (`Order.MaxLines`), ошибка — своя запись с именем правила.

**2. ValueObject abstract base (когда нужна кастомная equality)**
```csharp
public abstract class ValueObject
{
    protected abstract IEnumerable<object?> GetEqualityComponents();

    public override bool Equals(object? obj) { ... }
    public override int GetHashCode() { ... }
}

public sealed class Money : ValueObject
{
    public decimal Amount { get; }
    public string Currency { get; }

    protected override IEnumerable<object?> GetEqualityComponents()
    {
        yield return Amount;
        yield return Currency.ToUpperInvariant(); // нормализация при сравнении
    }
}
```

Используй `ValueObject` base только если нужна нормализация или исключение полей из сравнения. В остальных случаях — `record`.

## Репозитории

- Интерфейс репозитория (`IRepository<TAgg, TId>` и свои `IOrderRepository`) определяется в **Application** (ревизия ADR-005: порт принадлежит хендлерам), реализация — в инфраструктуре (`Koto.Infrastructure.EFCore`). Домен не знает о персистентности.
- `Add(aggregate)` и `Delete(aggregate)` — синхронные, только регистрируют намерение в change tracker, не делают I/O.
- `GetByIdAsync(id, ct)` — async, читает из БД.
- **Нет `SaveAsync`** — коммит делает Unit of Work: `TransactionBehavior` вызывает `IUnitOfWork.CommitAsync` после успешной команды. Хендлер не знает ни о `DbContext`, ни о транзакции; прямой `SaveChangesAsync` с несохранёнными событиями бросает исключение.
- `GetByIdAsync` возвращает агрегат целиком: части агрегата — owned или `AutoInclude` (иначе модель EF не строится). Другой агрегат — ссылка по id.
- Параллельные изменения одного агрегата не выигрывают оба: токен конкуренции по умолчанию, транзакция БД держится всё время хендлера, проигравшая команда откатывается целиком и повторяется `TransactionBehavior` в том же scope, после попыток — `general.aggregate.conflict` (ADR-029, ADR-035). Поэтому всё, что хендлер делает вне базы, должно переживать повтор, а медленный внешний вызов идёт до или после команды.
- Репозиторий работает только с агрегатами, не с отдельными сущностями внутри агрегата.

```csharp
// Application layer (Command Handler):
var order = await orders.GetByIdAsync(new OrderId(command.OrderId), ct);
if (order is null) return new OrderNotFound(command.OrderId);

return order.Cancel(command.Reason, clock.GetUtcNow());   // результат агрегата — ответ хендлера; коммит сделает TransactionBehavior
```

Результат метода агрегата нельзя отбрасывать: `order.Cancel(...);` отдельной строкой прячет отказ, а изменения
всё равно были бы закоммичены. Поэтому такой код не компилируется — ошибка `KOTO001` (ADR-028); сбросить
результат намеренно можно явно: `_ = order.Cancel(...);`.

## Strongly Typed IDs

Каждый агрегат имеет свой тип ID — не `Guid` напрямую:

```csharp
public sealed record OrderId(Guid Value) : StronglyTypedId<Guid>(Value)
{
    public static OrderId New() => new(Guid.NewGuid());
}
```

Record (не struct), унаследованный от `StronglyTypedId<T>`: EF Core-конвертеры регистрируются `KotoDbContext` автоматически (ADR-023), сравнение разных типов id — ошибка компиляции или исключение. `OrderId` с `CustomerId` не перепутать.

## Создание агрегатов — только через фабричные методы

`Entity<TId>.Id` имеет `protected set`, конструкторы базовых классов — `protected`, а конструкторы самого агрегата — `private`. Это сделано намеренно
(Always Valid Domain Model): нельзя создать невалидный агрегат снаружи и нельзя через
object-initializer (`new Order { Id = ... }`). Создавайте через статический фабричный метод, который
возвращает `Result<T>`:

```csharp
public sealed class Order : AggregateRoot<OrderId>
{
    private Order() { }                                  // для EF/ORM
    private Order(OrderId id, CustomerId customer) : base(id) { /* ... */ }

    public static Result<Order> Place(CustomerId customer, …) => /* правила → */ new Order(OrderId.New(), customer);
}
```

Фабрика агрегата названа бизнес-глаголом (`Place`, `Register`), `Create` — у value object (см. `naming.md`).

- **EF Core:** конструктор без параметров (`private` в `sealed`-классе) + backing fields материализуют агрегат при чтении — публичный сеттер `Id` не нужен.
- **Тесты:** строьте агрегаты тем же фабричным методом (или test-builder, вызывающим фабрику), а не object-initializer.

## Ошибки домена — record-типы

`Error` абстрактный: каждая ошибка — record, определённый рядом с агрегатом, свойства — её гарантированные данные
(см. `errors-and-results.md`):

```csharp
public sealed record OrderAlreadyCancelled(OrderId OrderId)
    : Error("orders.order.already-cancelled", "Заказ уже отменён.");

public Result Cancel(string reason, DateTimeOffset now)
{
    if (IsCancelled) return new OrderAlreadyCancelled(Id);
    …
    return Result.Ok;
}
```

Агрегат возвращает `Result` (операция без значения) или `Result<T>` и никогда не бросает исключения для ожидаемых отказов.

## Время

Метод домена, зависящий от времени, принимает `DateTimeOffset now` параметром; хендлер берёт его из `TimeProvider`.
Доменная модель не читает часы: правило «отменить можно в течение 30 минут» тестируется без ожидания и подмен.
Это проверяет однострочный тест `Layers.DomainShouldNotReadTheClock(assembly)` (IL всех методов домена); `Guid.NewGuid()`
допустим только там, где рождается идентичность — в типе id (`OrderId.New()`).

## Правило на два агрегата

Команда меняет **один** агрегат. Правило, которому нужен второй, пишется одним из трёх способов:

- меняется A, читается B — B передаётся методу A аргументом только для чтения: `meetup.Join(member, now)`;
- решение требует A и B и не принадлежит ни одному — доменный сервис (ниже), A принимает его результат;
- должны измениться оба — A меняется в команде и поднимает событие, B меняется в `IDomainEventHandler<TEvent>`
  (ADR-040) в той же транзакции: обработчик видит изменения A, его отказ отменяет всю команду, компенсация не нужна,
  промежуточного состояния никто не видит.

Читаемый агрегат не блокируется: токен конкуренции проверяется только у изменяемого. Если правило должно держаться
и при одновременном изменении B, данные принадлежат одному агрегату.

Цена третьего способа: команда держит строки обоих агрегатов до коммита, одновременные команды над ними встают в
очередь, ожидание кончается конфликтом и повтором, встречные изменения дают дедлок (проба переводов: 11–15 % отказов
при 3 попытках и 50 параллельных). Сначала спросить: может ли инвариант жить в одном агрегате, может ли второе изменение
идти после коммита (интеграционное событие)? Если нет — `await repository.LockAsync([a, b], ct)` первой строкой
хендлера: строки блокируются в порядке id, команды ждут по очереди (0 отказов при 50 и 200 параллельных). Второй id
известен только после чтения первого — прочитать id отдельным запросом без трекинга, заблокировать, загрузить и
сверить ссылку.

Конец команды, который должен сохраниться и всё же быть отказом клиенту (неверный код посчитан), — успех с исходом
(`Outcome`); отказ строит `Answer` эндпоинта.

## Domain Services

Используются только когда логика не принадлежит ни одному агрегату. Доменный сервис — чистая функция в доменном
проекте, названная по бизнесу (маркера в Koto нет): принимает агрегаты и значения только для чтения и возвращает
`Result<T>`, который потом принимает изменяемый агрегат.
```csharp
public static class Pricing
{
    public static Result<Money> For(Customer customer, Order order) => …;
}
```

Если для решения нужен ввод-вывод (тариф доставки у внешнего сервиса), это не доменный сервис, а порт приложения
(`IShippingCostCalculator` в Application, реализация в инфраструктуре); хендлер получает значение и передаёт его агрегату.
