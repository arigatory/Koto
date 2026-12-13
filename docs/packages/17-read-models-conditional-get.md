# Модели чтения в транзакции команды и условный GET — спецификация

**Версия:** 0.5.0-preview.12 | **Статус:** DONE
**Пакеты:** Koto.Application, Koto.Infrastructure.EFCore, Koto.EventSourcing.Marten, Koto.Testing,
Koto.Api.AspNetCore, Koto.Api.FastEndpoints
**Решения:** [ADR-045](../../adr/ADR-045-read-models-refreshed-once-per-commit.md),
[ADR-046](../../adr/ADR-046-conditional-get.md)

---

## Зачем

Сервис на Koto, который хочет отвечать на GET одним чтением по индексу, хранит готовый ответ: строку или документ
на ключ («заказы покупателя», «доска списка»). До этой версии такую строку мог обновлять только обработчик доменного
события, и у этого было два недостатка:

1. Команда, которая подняла несколько событий про один ключ (задача закрыта и три её подзадачи закрыты), пересчитывала
   одну и ту же строку несколько раз.
2. У «модели чтения» не было своего места в библиотеке: обновление выглядело как ещё одно правило над агрегатами.

Вторая часть про тот же быстрый ответ, но со стороны HTTP: клиент, у которого уже есть ответ на GET, не должен
получать его тело ещё раз.

## Цели

- Обновление модели чтения запрашивается по ключу и исполняется один раз за коммит, в транзакции команды.
- Работает одинаково на EF Core, Marten и в хранилище в памяти Koto.Testing; единице работы, написанной руками,
  достаточно уже существующего вызова `DomainEventDispatcher.DispatchAsync`.
- Две команды, которые одновременно обновляют один ключ, не оставляют устаревшую строку.
- GET-эндпоинт запроса отвечает `ETag` и на `If-None-Match` с тем же значением отвечает `304` без тела.

## Не цели

- Асинхронные проекции (после коммита, с догоняющим чтением). Для событийных агрегатов они есть в Marten.
- Перестроение всех моделей чтения одной кнопкой. Команда может запросить обновление любого числа ключей.
- Кэш на сервере: запрос исполняется каждый раз, `304` экономит только передачу и разбор тела.
- Хранение модели чтения: таблицу или документ и способ записи выбирает сервис.

---

## Часть 1. Модель чтения

### Публичный API (Koto.Application)

```csharp
namespace Koto.Application;

public interface IReadModelProjection<TKey> where TKey : notnull
{
    Task<AppResult> RefreshAsync(IReadOnlyCollection<TKey> keys, CancellationToken ct);
}

public interface IReadModels
{
    void Refresh<TProjection, TKey>(TKey key)
        where TProjection : IReadModelProjection<TKey>
        where TKey : notnull;
}

public sealed class ReadModelRefusedException : Exception   // Projection, Errors
```

`DomainEventDispatcher.DispatchAsync` получает вторую форму, с блокировкой ключей:

```csharp
Task DispatchAsync(
    Func<CancellationToken, Task<IReadOnlyList<IDomainEvent>>> saveAndTakeRaised,
    Func<IReadOnlyList<string>, CancellationToken, Task> lockReadModels,
    CancellationToken ct);
```

### Как это пишет сервис

```csharp
// Когда заказ размещён, модель чтения его покупателя устарела.
public sealed class RefreshTheCustomersOrders(IReadModels readModels) : IDomainEventHandler<OrderPlacedDomainEvent>
{
    public Task<AppResult> HandleAsync(OrderPlacedDomainEvent placed, CancellationToken ct)
    {
        readModels.Refresh<CustomerOrdersProjection, CustomerId>(placed.CustomerId);
        return Task.FromResult(AppResult.Ok);
    }
}

// Проекция: как из состояния получается строка модели чтения.
public sealed class CustomerOrdersProjection(IOrderRepository orders, ICustomerOrdersStore store)
    : IReadModelProjection<CustomerId>
{
    public async Task<AppResult> RefreshAsync(IReadOnlyCollection<CustomerId> customers, CancellationToken ct)
    {
        foreach (var customer in customers)
            store.Save(CustomerOrders.Of(customer, await orders.OfCustomerAsync(customer, ct)));
        return AppResult.Ok;
    }
}
```

Регистрация: `AddKotoApplication` находит проекции в тех же сборках, что и хендлеры.

### Поведение

| № | Правило |
|---|---|
| 1 | Запрос обновления ничего не читает и не пишет: он запоминает пару (проекция, ключ). Повторный запрос той же пары в том же коммите ничего не добавляет. |
| 2 | Запросить может хендлер команды и обработчик доменного события. Хендлер запроса с `IReadModels` в конструкторе — ошибка старта. Запрос там, где его не исполнит ни один коммит (звено конвейера до транзакции, `ToCommandAsync` консьюмера, после обновления моделей этого коммита), — исключение. |
| 3 | Проекции исполняются после последнего круга доменных событий, каждая один раз со всеми своими ключами, в порядке полных имён типов. |
| 4 | Всё, что записала проекция, сохраняет та же единица работы: после проекций диспетчер ещё раз вызывает `saveAndTakeRaised`. |
| 5 | Проекция не меняет агрегаты. Если после проекций нашлись доменные события, коммит падает с исключением, которое называет события и проекции. |
| 6 | Проекция не запрашивает обновление сама: исключение. |
| 7 | Отказ проекции (`AppResult` с ошибками) откатывает команду и становится её ответом (`ReadModelRefusedException` → `TransactionBehavior`). Исключение откатывает команду и доходит до вызывающего. |
| 8 | Повтор команды после проигранной гонки начинает с пустого набора запросов. Неудавшийся коммит ничего не оставляет следующему. |
| 9 | Запрос незарегистрированной проекции — исключение в точке запроса, с подсказкой. Зависимости проекций проверяются на старте вместе с хендлерами. |
| 10 | Команда и коммит из проекции запрещены теми же датчиками, что и из обработчика события (`NestedCommandException`, `EnsureTheCommandCommits`). |
| 11 | Перед проекциями единица работы блокирует ключи до конца транзакции, в одном порядке у всех команд. Вторая команда с тем же ключом ждёт коммита первой и читает уже её изменения. Ожидание ограничено двумя секундами, дальше попытка проигрывает гонку и команда повторяется. |

Блокировка (п. 11): EF Core на PostgreSQL и Marten — `pg_advisory_xact_lock` по хешу строки «тип проекции/ключ»
(текст ключа берётся в инвариантной культуре, все блокировки коммита — один оператор, так что две секунды даются на
все ключи вместе);
хранилище в памяти — те же блокировки, что у `LockAsync`. Единица работы, написанная руками, вызывает прежнюю форму
`DispatchAsync` и сериализует обновления сама, если ей это нужно.

### Koto.Testing

`InMemoryReadModel<TKey, TModel>` — модель чтения в `InMemoryUnitOfWork`: запись видна другим только после коммита,
откат её отбрасывает.

### Проверки

- Koto.Application.Tests: один запуск на проекцию за коммит; дедупликация ключей; порядок; отказ и исключение;
  пустой набор при повторе; запрет событий, запросов и команд из проекции; незарегистрированная проекция; хендлер
  запроса с `IReadModels`.
- Koto.Infrastructure.EFCore.Tests, Koto.EventSourcing.Marten.Tests, Koto.Testing.Tests: запись проекции сохраняется
  тем же коммитом и исчезает при откате; две команды над одним ключом не оставляют устаревшую строку.
- `samples/Shop`: модель «заказы покупателя», тест счастливого пути и отказа.

---

## Часть 2. Условный GET

### Поведение

| № | Правило |
|---|---|
| 1 | Успешный ответ с телом на GET получает `ETag: W/"…"` (SHA-256 от тела, первые 16 байт) и `Cache-Control: private, no-cache`. |
| 2 | Если `If-None-Match` запроса называет тот же тег (или `*`), ответ — `304 Not Modified` без тела, с теми же `ETag` и `Cache-Control`. |
| 3 | Отказ (конверт), `204` и ответы других методов не меняются. |
| 4 | `Cache-Control` и `ETag`, которые эндпоинт выставил сам, остаются как есть. |
| 5 | Включено по умолчанию. Выключается для сервиса: `AddKotoApi(o => o.ConditionalGet = false)`; для эндпоинта: `[NoConditionalGet]`. |

Где работает: `QueryEndpoint` и `MappedQueryEndpoint` (FastEndpoints), `ToHttpResult` (Minimal API) и
`ToActionResult` (MVC) пакета Koto.Api.AspNetCore — везде, где ответ на GET строится из `AppResult<T>`. В конвейер
ничего ставить не нужно: тело собирается там, где оно пишется.

Тег слабый: посредник, который сжимает ответ, меняет байты, но не смысл, а `If-None-Match` сравнивает теги слабым
сравнением.

### Проверки

Для каждого из трёх хостов: 200 с `ETag`; 304 на тот же тег; 200 на другой тег; отказ без `ETag`; оба выключателя.

---

## Что вошло сверх первой редакции

- Карта домена (`DomainMap`) показывает, какую проекцию просит обновить обработчик события или хендлер команды:
  `OrderPlacedDomainEvent` → `RefreshTheCustomersOrders`: refreshes `CustomerOrdersProjection`.
- Условный GET для Minimal API и MVC: в маршрутизированном GET `ToHttpResult` возвращает обёртку над `Ok<T>` (значение
  и статус видны через `IValueHttpResult<T>` и `IStatusCodeHttpResult`), `ToActionResult` — наследника
  `OkObjectResult`. Вне маршрутизированного запроса типы прежние.

## Открытые вопросы

- Проверка «событие меняет то, что показывает модель, а обновления никто не попросил». По коду её не вывести;
  пока это дело теста сценария.
- Блокировка ключей на провайдерах EF Core, отличных от PostgreSQL.
