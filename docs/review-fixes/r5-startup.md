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
- Смотрятся все публичные конструкторы хендлера, только прямые параметры (`IServiceProvider`, обёртки и фабрики не
  разворачиваются).
- Обработчики события берутся из сканируемых сборок и из регистраций в контейнере (тип реализации или экземпляр);
  регистрация фабрикой тип не называет и не видна.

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
>   common code in a service the handlers call. If the base is raised itself, give both an abstract base. Handlers
>   registered by hand are checked too, except factory registrations.

`src/Koto.Application/README.md`, start-up checks ("at registration" list) add:

> a query handler takes `IUnitOfWork` (a query that writes is a command; the check reads the handler's own
> constructor parameters, so a unit of work behind another service is not seen, and `ValidateHandlers = false` turns
> the check off);

`skills/koto/SKILL.md`, table of checks (short, next to the domain event row):

> | A handler of an event others derive from is refused: make the base `abstract` | start-up check |
> | A query handler does not take `IUnitOfWork` | start-up check |

Migration guide (preview.9 → preview.10): the two "Breaking changes" blocks above, plus the bullets:

> - A handler of a concrete event that other events derive from stops the start.
> - A query handler that takes `IUnitOfWork` stops the start.

## Чужие файлы

Разрешены оркестратором после ревью и сделаны только эти правки: XML-док `DomainEvent`
(`src/Koto.Domain/Events/DomainEvent.cs`, убраны трансляторы); хвост сообщения и `<exception>`
`AddKotoApplication` (`src/Koto.Application/ServiceCollectionExtensions.cs`).

## Не сделано и почему

- KOTO-правило «событие с наследниками должно быть `abstract`» (ревью предлагает «по желанию») — не в задании; запрет
  при старте закрывает дыру.
- README, скилл, миграция не тронуты: это поток документации.
- Наследник события в сборке, которую не упоминает ни один хендлер и репозиторий, не ищется (подозрение ревью).

## Ревью

`docs/koto-review-2026-12/round5/reviews/startup.md`, «принять после исправлений».

| Находка | Ответ |
|---|---|
| З-1, запрос из несканируемой сборки | Исправлено: проверка идёт по хендлерам. Тест: `ParcelContracts.ParcelWeightQuery` + `ParcelWeightHandler` в `Throws_when_a_query_handler_takes_the_unit_of_work`; был красный |
| З-2, обработчик, зарегистрированный руками | Исправлено: добавлены регистрации из контейнера (без фильтра по сборкам). `A_handler_registered_by_hand_is_held_to_the_same_rule`; был красный. Фабрики не видны — строка в тексте README |
| З-3, закрытый generic как база | Исправлено: наследник-generic сравнивается по цепочке `BaseType`, с учётом аргументов (`Measured<string>` не считается наследником `Measured<int>`). `OnMeasuredInt` |
| З-4, M3, M4, M5, M8 зелёные | Добавлены `ParcelTagged<TTag>`, `ParcelMisplaced` (`[NoHandler]`), `ShelfEvent` в `EventRules.Domain`, `WeighHandler` (команда). Проверено: M3, M4, M5, M8, а также «без регистраций» и «без цепочки generic» дают красные тесты |
| З-5, `IUnitOfWork` за сервисом или обёрткой | Проверка не расширена (сервис, общий для команд и запросов, дал бы ложные отказы); честная строка в тексте README |
| З-6, текст отказа | Generic-имена читаемые (`ParcelTagged<TTag>`); добавлено «if X is raised itself, give both an abstract base instead» |
| З-7, «translator» и хвост сообщения | Исправлено, см. «Чужие файлы» |

Проверки после исправлений: `dotnet build Koto.slnx` — 0 предупреждений; `Koto.Application.Tests` 208/208;
`sync-snippets.py --check`, `check-skill-names.py` чистые. В первом прогоне `scripts/test-fast.sh --all` упал один тест
`Koto.Api.FastEndpoints.Tests` (103/104; имя не сохранилось). Четыре прогона этого проекта и шесть полных быстрых после
него зелёные, воспроизвести не удалось; связь с этой веткой не установлена.
