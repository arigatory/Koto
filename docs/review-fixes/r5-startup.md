# r5-startup: стартовые проверки (пятое ревью, поток В)

## Сделано

1. **Н5-1.** `DomainEventHandlersCheck` отказывает в старте обработчику события, от которого наследуются другие
   события (в доменных сборках, `KotoApplicationAssemblies.DomainAssembliesOf`). Сообщение называет обработчик, тип,
   всех неабстрактных наследников и выход. Проверки абстрактного базового типа и интерфейса остались, тексты те же.
2. **Н5-2.** `HandlerRegistrationValidator` отказывает, если хендлер запроса берёт `IUnitOfWork` (или свой интерфейс,
   унаследованный от него) в конструкторе: `AddKotoApplication` бросает при регистрации, как и на остальные ошибки формы
   запроса.
3. XML-док `IntegrationEvent`: вместо трансляторов — поле доменного события с моментом или `TimeProvider` в хендлере.

## Критерии приёмки

| Критерий | Доказательство |
|---|---|
| Обработчик типа с наследниками останавливает старт; текст называет обработчик, тип, наследников, выход | `KotoStartupChecksTests.A_handler_of_an_event_that_other_events_derive_from_stops_the_start` (фикстура `ParcelEvent ← ParcelMoved ← ParcelDelivered`, по пробе R5-2); до исправления красный: `Expected lines to contain a single item matching l.Contains("EventRules.OnAnyParcelEvent handles"), but no such item was found` |
| Законные случаи зелёные | тот же тест: обработчик листа (`OnParcelDelivered`), `[NoHandler]` на конкретном базовом типе без обработчика (`SealRecorded`/`SealBroken`), абстрактная база с обработчиком листа (`CrateEvent`/`OnCrateOpened`) |
| Запрос с `IUnitOfWork` останавливает старт | `HandlerValidationTests.Throws_when_a_query_handler_takes_the_unit_of_work` (сам `IUnitOfWork` и свой интерфейс); до исправления красный |
| XML-док поправлен | `src/Koto.Application/Integration/IntegrationEvent.cs` |
| Сборка, быстрые тесты, скрипты | `dotnet build Koto.slnx` — 0 предупреждений; `scripts/test-fast.sh --all` — все зелёные (`Koto.Application.Tests` 207/207); `sync-snippets.py --check` и `check-skill-names.py` чистые |

На запрете Н5-2 законные тесты, фикстуры и `samples/` не упали, поэтому вопроса оркестратору нет.

## Решил сам

- «Наследники» — неабстрактные события (в том числе generic-определения). Абстрактный наследник без листьев не
  поднимается никем, отказывать из-за него незачем.
- Наследник с `[NoHandler]` тоже считается: обработчик базового типа всё равно выглядит как «любое такое событие».
- Проверка запроса стоит рядом с остальными проверками формы в `HandlerRegistrationValidator`, поэтому, как и они,
  выключается `ValidateHandlers = false` (хендлеры, зарегистрированные руками, не проверяются).
- Смотрятся все публичные конструкторы хендлера, только прямые параметры (`IServiceProvider` и фабрики не
  разворачиваются).

## Ломающие изменения

A handler of an event that other events derive from stops the start (it was never called for them):

```csharp
// before: starts, OnAnyParcelEvent never runs for ParcelShipped
public record ParcelEvent(ParcelId Id) : DomainEvent;
public sealed record ParcelShipped(ParcelId Id) : ParcelEvent(Id);
public sealed class OnAnyParcelEvent : IDomainEventHandler<ParcelEvent> { … }

// after: an abstract base, one handler per concrete event, shared code in a service
public abstract record ParcelEvent(ParcelId Id) : DomainEvent;
public sealed class OnParcelShipped(ParcelAudit audit) : IDomainEventHandler<ParcelShipped> { … }
```

A query handler that takes `IUnitOfWork` stops the start:

```csharp
// before: a query that writes and commits by itself — no transaction, no repeat after a conflict
public sealed record Touch(Guid Id) : IQuery<int>;
public sealed class TouchHandler(IParcels parcels, IUnitOfWork unitOfWork) : IQueryHandler<Touch, int> { … }

// after: it is a command, committed by AddTransactionBehavior()
public sealed record Touch(Guid Id) : ICommand<int>;
public sealed class TouchHandler(IParcels parcels) : ICommandHandler<Touch, int> { … }
```

## Тексты для README, скилла, руководства миграции

`src/Koto.Application/README.md`, Domain events, first bullet:

> - A handler handles one concrete event: Koto finds handlers by the exact type of the event, so a handler of
>   `DomainEvent`, of an abstract event, of an interface or of an event that other events derive from would not run for
>   them — the service does not start with one. Make a shared base `abstract`, handle each concrete event, and put the
>   common code in a service the handlers call.

`src/Koto.Application/README.md`, start-up checks ("at registration" list) add:

> a query handler takes `IUnitOfWork` (a query that writes is a command);

`skills/koto/SKILL.md`, table of checks (short, next to the domain event row):

> | A handler of an event others derive from is refused: make the base `abstract` | start-up check |
> | A query handler does not take `IUnitOfWork` | start-up check |

Migration guide (preview.9 → preview.10): the two "Breaking changes" blocks above, plus the bullets:

> - A handler of a concrete event that other events derive from stops the start.
> - A query handler that takes `IUnitOfWork` stops the start.

## Чужие файлы

Необязательная правка `src/Koto.Application/ServiceCollectionExtensions.cs` (не мой файл): XML-док и хвост сообщения
`AddKotoApplication` называют только число хендлеров и тип результата. Текст причины в самом списке уже полный.

- в `<exception>`: `A scanned command or query has no handler, several, or a result wrapper as its result type, or a query handler takes IUnitOfWork.`
- в сообщении: `"\nEvery command and query needs exactly one handler and a bare result type; a query handler does not write. "`

## Не сделано и почему

- KOTO-правило «событие с наследниками должно быть `abstract`» (ревью предлагает «по желанию») — не в задании; запрет
  при старте закрывает дыру.
- README, скилл, миграция не тронуты: это поток документации.

## Ревью

(заполняется после независимой проверки)
