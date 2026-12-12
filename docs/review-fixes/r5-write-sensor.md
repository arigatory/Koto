# Раунд 5, поток Г (r5-sensor): датчик в точке записи

Бриф: `/Users/ivan/source/koto/docs/koto-review-2026-12/fix5-briefs/write-sensor.md`, находка 3 ревью 5
(`review5/reports/probe5-consumer.md` §4.1, `review5-runtime.md` мелочь 5), решение владельца в `owner-round5.md`.
Ветка `fix/rv5-write-sensor` от `52b1e3b` (шов потока Б: `RunningCommand.TransactionIsOpen`).

## Сделано

Датчик получился, простой вариант не понадобился.

1. **Флаг потока** — `Koto.Application.WolverineHandlerFlow` (новый файл `src/Koto.Application/Pipeline/WolverineHandlerFlow.cs`),
   три метода: `Run Enter(Type message)`, `Leave(Run run)`, `EnsureACommandWrites(Type storage)`. Публичный, потому
   что его зовёт код, который генерирует Wolverine, и три пакета, а у Koto.Application нет `InternalsVisibleTo`.
   `Run` — непрозрачный объект прогона: публичных членов и конструктора у него нет (после ревью, В1).
2. **Вход и выход** — `Koto.Messaging.Wolverine/Middleware/WolverineHandlerFlowFrame.cs`: политика
   `WolverineHandlerFlowPolicy` (internal) ставит первым кадром в код каждого хендлера
   `var run = Enter(typeof(TMessage)); try { … } finally { Leave(run); }`. Политику добавляет `KotoPoliciesLast` — после политик
   самого сервиса, поэтому его middleware оказывается внутри отметки.
3. **Проверка в хранилище**:
   - `KotoDbContext.SaveChanges(bool)` и `SaveChangesAsync(bool, CancellationToken)` — первой строкой, до `PrepareSave()`;
   - Marten — слушатель `WolverineHandlerSaves` (internal, `BeforeSaveChangesAsync`) на уровне хранилища
     (`opts.Listeners` в `AddKotoMarten`): действует на любую сессию, в том числе открытую хендлером из `IDocumentStore`.
4. **Стартовая проверка видит больше** (`StorageInWolverineHandlersCheck`): ключевые регистрации по типу
   (`[FromKeyedServices]` у параметра хендлера и у параметра конструктора сервиса, `KeyedService.AnyKey`),
   `IEnumerable<T>`, `Lazy<T>`, `Func<T>` разворачиваются до `T` (ключ сохраняется). Фабрику она по-прежнему не видит —
   это теперь работа датчика.

Правило датчика, одна строка: исключение, если в потоке идёт хендлер Wolverine и **нет** открытой транзакции команды,
которую этот хендлер отправил.

```csharp
public static void EnsureACommandWrites(Type storage)
{
    if (Going(Current.Value) is not { } run)                 // не хендлер Wolverine: одно чтение AsyncLocal
        return;                                              // Going: сам прогон или ближайший идущий над ним
    if (RunningCommand.TransactionIsOpen && !run.InsideACommand) // команда, отправленная хендлером, пишет
        return;
    throw new InvalidOperationException(…);
}
```

Текст исключения (EF; у Marten вместо `LedgerDb` — `IDocumentSession`):

```
Koto: LedgerDb was saved while Wolverine handled WriteThroughAFactory, outside the transaction of a command, and
nothing was written. Only the Koto unit of work commits (ADR-042): a Wolverine handler sends a command through
ICqrsDispatcher, and the command's handler makes the write; a consumer of an integration event derives from
IntegrationEventConsumerBase<TEvent> and returns the command from ToCommandAsync.
```

### Как флаг входит в поток и как выходит

Код, который Wolverine сгенерировал для хендлера (снято с `HandlerChain.SourceCode`, сокращено):

```csharp
public override async Task HandleAsync(MessageContext context, CancellationToken cancellation)
{
    await using var serviceScope = _serviceScopeFactory.CreateAsyncScope();
    var cqrsDispatcher = …GetRequiredService<Koto.Application.ICqrsDispatcher>(serviceScope.ServiceProvider);
    var shipRequested = (ShipRequested)context.Envelope.Message;
    var kotoWolverineHandlerRun = Koto.Application.WolverineHandlerFlow.Enter(typeof(ShipRequested));
    try
    {
        Koto.Messaging.Wolverine.Middleware.CorrelationIdMiddleware.Before(context.Envelope);
        // middleware сервиса, Before/Load/Validate класса хендлера, new Handler(...)
        await SendsACommand.Handle(shipRequested, cqrsDispatcher, cancellation).ConfigureAwait(false);
        // After/Finally, каскадные сообщения
    }
    finally
    {
        Koto.Application.WolverineHandlerFlow.Leave(kotoWolverineHandlerRun);
    }
}
```

- **Вход.** `Enter` пишет в `AsyncLocal<Run?>` объект `Run` (тип сообщения, внешний хендлер, «вызван изнутри команды»).
  Кадр синхронный, запись происходит в самом методе хендлера: всё, что он ждёт, отметку видит; тот, кто его вызвал, — нет.
- **Выход.** `Leave(run)` в `finally` (исключение хендлера тоже) делает одно: **гасит переданный объект**
  (`Run.Running = false`, `volatile`). Поток он не трогает и никакой другой прогон не гасит. Таймер, очередь, фоновая
  задача, которые захватили `ExecutionContext` во время хендлера, держат погашенный `Run` и хендлером больше не
  считаются. Просто убрать значение из `AsyncLocal` для этого мало — копия контекста осталась бы «в хендлере» навсегда.
- **Проверка смотрит сквозь погашенные прогоны** (`Going`): от прогона в потоке идёт вверх по `Outer` до первого
  идущего. Вложенный хендлер закончился — идёт внешний; все закончились — потока хендлера нет.
- **Прогон держит только идущие** (перепроверка 2). `Enter` ставит новый прогон на ближайший идущий и по дороге
  отпускает погашенные по всей цепочке вверх: каждому идущему прогону `Outer` переставляется на ближайший идущий над
  ним. Прогон держит не больше прогонов, чем шло в момент его входа; истории сообщений он не держит.
- **Не выключатель** (ревью, В1 и перепроверка). Прогон хендлера лежит в локальной переменной сгенерированного кода,
  коду хендлера он недоступен. Всё, что код может, — завести свои прогоны поверх (`Enter`) и погасить их (`Leave`),
  в любом порядке и в любом потоке; прогон хендлера при этом остаётся идущим и остаётся в цепочке, и проверка его
  находит.
- **Следующее сообщение.** `HandleAsync` вызывается из асинхронных методов Wolverine (`Executor`), запись в `AsyncLocal`
  наружу из них не выходит; если бы вышла (синхронный хендлер, `Task.CompletedTask`), в потоке остался бы погашенный
  прогон, сквозь который проверка смотрит.
- **Хендлер, вызванный изнутри команды** (`IMessageBus.InvokeAsync` из хендлера команды). Транзакция команды в потоке
  открыта, но у такого хендлера свой scope и своё соединение, его запись в транзакцию команды не входит. `Enter`
  запоминает `RunningCommand.TransactionIsOpen` на входе (`InsideACommand`), и запись такого хендлера — исключение
  с добавкой «This handler was invoked from inside a command…». Отправить команду он не может: команда не отправляет
  команд (`NestedCommandException`).

### Дорога → что происходит

| Дорога | Поток отмечен | Транзакция команды | Запись |
|---|---|---|---|
| HTTP-эндпоинт → команда | нет | открыта | проходит; датчик — одно чтение `AsyncLocal` |
| Задача Koto.Scheduling → команда | нет | открыта | проходит |
| Код вне хендлера Wolverine сохраняет сам (тест, сидирование, hosted service) | нет | нет | проходит, как раньше: датчик про хендлеры Wolverine |
| Консьюмер Koto → `ToCommandAsync` → команда | да | открыта на время команды | проходит, отметка о потреблении в той же транзакции |
| Обычный хендлер Wolverine → `ICqrsDispatcher.SendAsync` | да | открыта на время команды | проходит |
| Две команды подряд из одного хендлера | да | своя у каждой | обе проходят |
| Сброс outbox Wolverine внутри коммита единицы работы | да | открыта | проходит (EF: `SaveChangesAsync` в `CommitAsync`; Marten: сохранение сессии) |
| Сообщение, которое коммит положил в локальную очередь → его консьюмер → команда | своя отметка | своя | проходит |
| Хендлер сохраняет сам (фабрика, ключевая фабрика, `IEnumerable` поверх фабрики) | да | нет | **исключение, строки нет** |
| Хендлер сохраняет после своей команды | да | уже закрыта | **исключение**; запись команды остаётся |
| Консьюмер пишет в `ToCommandAsync` | да | ещё нет | **исключение**; команда не отправлена, событие не отмечено |
| Middleware сервиса, `Before`/`After` класса хендлера, конструктор хендлера | да | нет | **исключение** |
| Хендлер, вызванный `InvokeAsync` изнутри команды, сохраняет в своём scope | да (`InsideACommand`) | открыта чужая | **исключение** |
| Отложенный повтор (`ScheduleRetry`) | своя отметка на попытку | — | как у первой попытки: команда пишет, сам хендлер — исключение |
| Работа, которую хендлер запустил и не дождался: во время хендлера | да (захваченный поток) | нет | **исключение** |
| …она же после конца хендлера | нет (`Run` погашен) | нет | проходит — датчик этого не видит |

После исключения сообщение идёт по политике ошибок сервиса как любое другое: политика Koto повторяет и отправляет
в dead letter, отдельного правила для датчика нет.

## Критерии приёмки

| № | Критерий | Доказательство |
|---|---|---|
| 1 | Сохранение `KotoDbContext` / сессии Marten в потоке хендлера Wolverine без транзакции команды — исключение, ничего не записано, текст называет дорогу | EF: `tests/Koto.Infrastructure.EFCore.Tests/OneRoad/WolverineHandlerWritesTests.cs`; Marten: `tests/Koto.EventSourcing.Marten.Tests/WolverineHandlerWritesTests.cs`. Хелпер `TheSensorStopped` проверяет текст («was saved while Wolverine handled {Message}, outside the transaction of a command», «nothing was written», «a Wolverine handler sends a command through ICqrsDispatcher», «the command's handler makes the write») и что сообщение не в `MessageSucceeded`; каждый тест затем читает базу |
| 1 | Три обхода из пробы, EF и Marten: старт проходит, запись — исключение, строки нет | `A_handler_that_saves_through_a_service_registered_with_a_factory_writes_nothing` (EF: `SaveChanges` и `SaveChangesAsync`), `…through_a_keyed_service…` (Marten: сессия, открытая из `IDocumentStore`), `…through_IEnumerable…`. См. «Решил сам» 1 — почему формы спрятаны за фабрику |
| 1 | Без датчика красные | до датчика (EF): `Failed: 10, Passed: 7, Total: 17`; мутации в конце раздела |
| 2 | Разрешённые дороги зелёные | в обоих файлах: `A_consumer_sends_its_command_and_the_mark_commits_with_it`, `A_wolverine_handler_sends_a_command_through_the_dispatcher`, `A_wolverine_handler_sends_two_commands_in_a_row…`, `A_command_of_a_request_saves_as_before`, `A_scheduled_job_sends_its_command` (задача вызвана как её вызывает Quartz — `ExecuteAsync` в scope; сам Quartz в тесте не поднят), `The_outbox_is_flushed_inside_the_commit_and_the_consumer_it_feeds_sends_its_command` |
| 2 | Запись в `ToCommandAsync` консьюмера — исключение | `A_consumer_that_saves_in_ToCommandAsync_writes_nothing_and_consumes_nothing` (нет ни записи, ни агрегата команды, ни отметки в `koto.consumed_messages`) |
| 3 | Флаг не протекает: следующее сообщение, локальные очереди из коммита, отложенные повторы, чистый поток после выхода | на хранилище: `The_next_message_of_the_queue_meets_a_clean_flow` (одна последовательная очередь: команда, запись, команда, запись), `The_outbox_is_flushed_inside_the_commit…`, `A_delayed_retry_runs_in_a_flow_of_its_own` (обе ветки), `After_the_handler_returns_the_callers_flow_saves_as_before`. Механизм, без Docker (`tests/Koto.Messaging.Wolverine.Tests/WolverineHandlerFlowTests.cs`): `Work_that_captured_the_flow_of_a_handler_saves_once_the_handler_is_over` (хендлер завершился и хендлер упал), `The_flow_that_invoked_a_handler_saves_after_it`, `What_Wolverine_does_after_a_handler_that_threw_is_not_in_its_flow`, `The_handler_of_a_message_a_command_handed_to_Wolverine_is_not_inside_that_command` (publish и schedule изнутри открытой транзакции), `Leaving_restores_the_flow_as_it_was`, `Leaving_a_handler_invoked_from_another_one_returns_to_that_one` |
| 4 | Путь HTTP-команды не дорожает | код: вне хендлера `EnsureACommandWrites` — `if (Current.Value is not { Running: true } run) return;`, `Enter` вызывает только сгенерированный код хендлера Wolverine. Тест `Outside_a_handler_the_check_allocates_nothing_and_writes_nothing_into_the_flow`: 10 000 вызовов, `GC.GetAllocatedBytesForCurrentThread()` не изменился (0 байт), `ExecutionContext.Capture()` — тот же объект (запись в `AsyncLocal` заменила бы его) |
| 5 | Стартовая проверка: ключевые регистрации, `IEnumerable<>`, `Lazy<>`, `Func<>` | `tests/Koto.Messaging.Wolverine.Postgres.Tests/OneRoad/StorageInWolverineHandlersTests.cs`, семь новых строк `A_wolverine_handler_that_takes_storage_stops_the_start` (ключ у параметра хендлера; `IEnumerable<ParcelDb>`; `Lazy<ParcelDb>`; `Func<ParcelDb>`; ключ у параметра конструктора сервиса; `[FromKeyedServices] IEnumerable<IParcelWriter>`; `Lazy<IEnumerable<ParcelService>>`) и `A_wolverine_handler_that_takes_a_keyed_service_without_storage_starts` (тот же интерфейс под другим ключом — старт проходит). Точные формы пробы: `The_forms_of_the_probe_the_registrations_show_stop_the_start` в файлах EF и Marten. До правки: `Failed: 7, Passed: 14, Total: 21` |
| 5 | Текст README: что ловит проверка, что датчик, чего не видит никто | раздел «Тексты» ниже |
| 6 | Публичный API минимален, настроек «выключить» нет | один публичный тип `WolverineHandlerFlow` (три метода и непрозрачный `Run`) в Koto.Application; в Koto.Messaging.Wolverine, EFCore и Marten публичного API не прибавилось; опций нет. `Leave` не выключатель: `Leaving_a_run_that_is_not_the_handlers_does_not_take_the_handler_out_of_its_flow`, `Two_runs_left_out_of_order_do_not_take_the_handler_out_of_its_flow`, `A_handler_cannot_leave_its_own_flow` (четыре последовательности), на хранилище — `A_handler_that_leaves_a_run_of_its_own_before_it_saves_writes_nothing` (EF и Marten) |
| 7 | Ложных срабатываний на законных дорогах нет | полные тесты своих пакетов зелёные (ниже): существующие консьюмеры, outbox, саги через `ToCommandAsync`, Marten с Wolverine |

Проверки (после перепроверки 2, на дереве, слитом с `fix/review-2026-12` `d472776`):

```
dotnet build Koto.slnx                         0 Warning(s), 0 Error(s)
scripts/test-fast.sh --all                     все проекты Passed (17 сборок), восемь прогонов подряд
dotnet test tests/Koto.Application.Tests                    Passed 235
dotnet test tests/Koto.Testing.Tests                        Passed 172, Skipped 1 (был пропущен и до меня)
dotnet test tests/Koto.Infrastructure.EFCore.Tests          Passed 89
dotnet test tests/Koto.EventSourcing.Marten.Tests           Passed 73
dotnet test tests/Koto.Messaging.Wolverine.Tests            Passed 95
dotnet test tests/Koto.Messaging.Wolverine.Postgres.Tests   Passed 92
dotnet test tests/Koto.Testing.Integration.Tests            Passed 17
dotnet test samples/Bonus/Bonus.Tests                       Passed 138 (с Integration)
python3 scripts/sync-snippets.py --check       out of date: nothing
python3 scripts/check-skill-names.py           329 references, all known
```

Полный `dotnet test Koto.slnx`, нагрузку и `kill -9` не запускал (правило брифа).

### Мутации

Каждая — одна правка в исправлении, прогон файла тестов, откат.

| Мутация | Файл тестов | Что упало |
|---|---|---|
| политика отметки не добавлена (`KotoPoliciesLast`) | `WolverineHandlerFlowTests` | 17 из 29 |
| кадр в конце кода хендлера, а не первым | то же | `A_middleware_the_service_added_first_runs_in_the_flow_of_the_handler` |
| кадр не зовёт `Leave` | то же | `Work_that_captured_the_flow_of_a_handler_saves_once_the_handler_is_over` (обе строки) |
| `Leave` после кода хендлера, без `try/finally` | то же | `Work_that_captured…(theHandlerFails: True)` |
| `Leave` не гасит `Run` | то же | 7: `Work_that_captured…` (обе строки), `Leaving_restores_the_flow_as_it_was`, `Leaving_a_handler_invoked_from_another_one…`, `Leaving_a_run_that_is_not_the_handlers…`, `Two_runs_left_out_of_order…`, `A_run_that_is_over_is_not_kept…` |
| `Leave` гасит идущий прогон потока, а не переданный (выключатель, как до ревью) | то же; EF; Marten | `Leaving_a_run_that_is_not_the_handlers…`, `A_handler_cannot_leave_its_own_flow`; по одному `A_handler_that_leaves_a_run_of_its_own_before_it_saves_writes_nothing` |
| проверка не смотрит сквозь погашенные прогоны (форма до перепроверки) | то же; EF; Marten | `Two_runs_left_out_of_order…`, `A_handler_cannot_leave_its_own_flow` (3 строки из 4), `Leaving_a_handler_invoked_from_another_one…`, `Leaving_a_run_that_is_not_the_handlers…`; по одному `A_handler_that_leaves_a_run…` |
| `Enter` не помнит прогон, на который встал | `WolverineHandlerFlowTests` | те же 7 |
| `Enter` тянет за собой погашенный прогон | то же | `A_run_that_is_over_is_not_kept_by_the_next_one` |
| `Enter` не отпускает погашенные (до перепроверки 2) | то же | `Runs_that_overlap_are_not_kept` (3 строки), `The_handlers_of_a_poller_are_not_kept` (2 строки) |
| `Enter` отпускает на один уровень (форма ревьюера) | то же | `Runs_that_overlap_are_not_kept` (перекрытие 2 и 5), `The_handlers_of_a_poller_are_not_kept` (2 строки) |
| `Enter` при сжатии пропускает идущий прогон | то же | `A_handler_cannot_leave_its_own_flow`, `Two_runs_left_out_of_order…` |
| `InsideACommand` всегда `false` | то же | `A_handler_invoked_from_inside_a_command_does_not_save` |
| условие `InsideACommand` перевёрнуто | то же | 3 теста: `The_command_a_handler_sends_saves…`, `A_handler_invoked_from_inside_a_command…`, `The_handler_of_a_message_a_command_handed_to_Wolverine…` |
| нет проверки в `KotoDbContext.SaveChanges(bool)` | EF `WolverineHandlerWritesTests` | `A_handler_that_saves_through_a_service_registered_with_a_factory…(sync: True)` |
| нет проверки в `KotoDbContext.SaveChangesAsync` | то же | 10 из 20 |
| слушатель Marten не добавлен | Marten `WolverineHandlerWritesTests` | 9 из 18 |
| нет проверки в `InMemoryUnitOfWork.CommitAsync` | `InMemoryWolverineHandlerTests` | `A_commit_in_the_flow_of_a_wolverine_handler_throws_and_writes_nothing` |
| проверка не разворачивает `IEnumerable<>` | `StorageInWolverineHandlersTests` | 3 строки |
| …`Lazy<>` | то же | 2 строки |
| …`Func<>` | то же | 1 строка |
| ключевые регистрации не читаются | то же | 4 строки |
| ключ не сравнивается (любой ключ подходит) | то же | `A_wolverine_handler_that_takes_a_keyed_service_without_storage_starts` |
| ключ параметра конструктора сервиса не читается | то же | 3: строки `ShipsThroughAServiceWithAKeyedWriter`, `ShipsAtTheStorageDesk`, `StampsAtTheLogBooth` |
| `[FromKeyedServices]` без ключа читается как «без ключа» (как до ревью) | то же | строка `ShipsAtTheStorageDesk` (пропуск) и `StampsAtTheLogBooth` (ложная остановка) |
| `[FromKeyedServices(null)]` наследует ключ | то же | строка `StampsInTheArchive` |
| обёртка теряет ключ | то же | строка `WritesThroughEveryKeyedWriter` |
| `InsideACommand` всегда `false` | EF `WolverineHandlerWritesTests` | ничего — см. ниже |

Честно о трёх группах тестов:

- Правило «хендлер, вызванный изнутри команды, не пишет» проверено на уровне флага
  (`A_handler_invoked_from_inside_a_command_does_not_save`), на настоящем хранилище теста нет: проверка в хранилище —
  тот же вызов `EnsureACommandWrites`, а инлайн-вызов с отказом ждёт cooldown Koto 4 с.
- Тесты «не протекает» на хранилище (`After_the_handler_returns…`, `The_next_message…`, `A_delayed_retry…`) падают
  без датчика целиком, но мутации выхода (`Leave` не вызван, `Run` не погашен) их не роняли (прогон до ревью): вызов хендлера в Wolverine
  идёт через асинхронные методы, и запись в `AsyncLocal` наружу не выходит сама. Это сторожа критерия 3 на настоящем
  хранилище; сам механизм выхода доказывают тесты без Docker, которые эти мутации роняют.
- `The_handler_of_a_message_a_command_handed_to_Wolverine_is_not_inside_that_command` сторожит шов с потоком Б
  (`TransactionIsOpen` не уезжает в очередь или таймер, который Wolverine завёл внутри транзакции); мутацией моего кода
  ловится только грубой (перевёрнутое условие).
- `The_handler_is_built_inside_the_mark_and_the_services_it_takes_before_it` закрепляет границу датчика, а не
  исправление: если Wolverine поменяет порядок, тест скажет, что строку README пора править.

## Решил сам

1. **Формы обходов в тестах датчика спрятаны за фабрику.** Критерий 5 закрывает две из трёх форм пробы уже на старте
   (ключевая регистрация по типу, `IEnumerable<Db>`), поэтому «старт проходит» для них больше не правда. Тесты датчика
   берут то, чего стартовая проверка не видит по условию брифа: фабрика, ключевая фабрика, `IEnumerable` поверх
   фабрики; у Marten ключевой сервис открывает свою сессию из `IDocumentStore`. Точные формы пробы стали тестом
   «останавливают старт» (EF и Marten).
2. **Имя и форма.** `WolverineHandlerFlow` — «поток хендлера Wolverine»; `EnsureACommandWrites` называет правило
   (пишет команда). Исключение — `InvalidOperationException`, как у остальных нарушений одной дороги, нового типа нет.
3. **Кадр кодогенерации, а не класс middleware.** Middleware Wolverine — публичный класс с `Before`/`Finally`; кадр
   internal, стоит первым и даёт настоящий `try/finally`. Публичного типа в Koto.Messaging.Wolverine не прибавилось.
4. **`InsideACommand`** (хендлер, вызванный изнутри команды, не пишет): без него `InvokeAsync` из хендлера команды был бы
   обходом — транзакция в потоке открыта, а запись идёт мимо неё, в чужом соединении.
5. **Гашение `Run` при выходе** — защита от захваченного `ExecutionContext`; `Enter` не цепляет погашенный внешний
   `Run`, иначе повторяющееся по таймеру сообщение растило бы цепочку объектов.
6. **Marten — слушатель хранилища**, не сессии scope: обход «открыл свою сессию из `IDocumentStore`» (review4-runtime 5)
   закрывается тем же местом. Marten пропускает сохранение без изменений вместе со слушателями — отказывать там не в чем.
7. **Стартовая проверка не идёт за фабрикой и за готовым экземпляром** (`ImplementationFactory`,
   `ImplementationInstance`) — по брифу. Конкретный класс, у которого есть регистрация на другой тип
   (`AddScoped<Base, Derived>`), теперь тоже читается.
8. **Тестовые хосты включают `AlwaysUseServiceLocationFor<IAccountWriter>()`**: Wolverine 6 сам отказывается
   генерировать код для сервиса из фабрики (первое сообщение — `InvalidServiceLocationException`), и сервис, который
   на это наткнулся, добавляет именно эту строку (review5-runtime, мелочь 5). После неё его не останавливало ничего.
9. **Тесты.** Падающие случаи публикуются и ждутся отслеживаемой сессией, а не `InvokeAsync`: инлайн-вызов берёт первое
   правило с инлайн-повтором, то есть cooldown Koto (4 с на случай), даже при правиле сервиса `MoveToErrorQueue`.
   Фикстуры `tests/Fixtures/Ledger` (EF) и `tests/Fixtures/Vaults` (Marten) — отдельные сборки, чтобы хосты других тестов
   не находили их хендлеры.
10. **Исключение датчика идёт по общей политике ошибок** (повторы Koto, затем dead letter). Отдельное правило «сразу
    в dead letter» — новый механизм ради ошибки программиста; не стал.

## Ломающие изменения

**1. A Wolverine handler that saves storage itself throws at the save.**

```csharp
// before: the factory hid the DbContext from the start-up check; the service started and the handler
// wrote past the unit of work (no transaction of a command, no domain events, no retry on a conflict)
services.AddScoped<IAccountWriter>(sp => new AccountWriter(sp.GetRequiredService<LedgerDb>()));

public static Task Handle(AccountRequested message, IAccountWriter writer) =>
    writer.OpenAsync(message.AccountId, message.Owner);        // db.SaveChangesAsync() inside

// after: the same code throws InvalidOperationException at SaveChangesAsync, nothing is written:
// "Koto: LedgerDb was saved while Wolverine handled AccountRequested, outside the transaction of a command…"
// The write belongs to a command:
public static Task Handle(AccountRequested message, ICqrsDispatcher dispatcher, CancellationToken ct) =>
    dispatcher.SendAsync(new OpenAccount(message.AccountId, message.Owner), ct);
```

The same holds for a Marten session of `AddKotoMarten` (the scope's `IDocumentSession` or one opened from
`IDocumentStore`), for a consumer that writes in `ToCommandAsync`, for a middleware of the service, and for a Wolverine
handler invoked with `IMessageBus.InvokeAsync` from inside a command.

Consequence, not covered by a test of its own: anything of Wolverine that saves a `KotoDbContext` or a session of the
Koto store in the flow of a handler — `[Transactional]` / `AutoApplyTransactions`, a Wolverine saga stored there — throws
at the save as well. ADR-042 already took those roads away; until now some of them got through.

**2. The start-up check reads keyed registrations and wrappers.**

```csharp
// before: both started
services.AddKeyedScoped<IAccountWriter, AccountWriter>("ledger");          // AccountWriter(LedgerDb db)
public static Task Handle(Note note, [FromKeyedServices("ledger")] IAccountWriter writer) => …;
public static Task Handle(Note note, IEnumerable<LedgerDb> contexts) => …;  // also Lazy<LedgerDb>, Func<LedgerDb>

// after: the host does not start
// "…WritesThroughAKeyedService takes IAccountWriter → LedgerDb"
// "…SavesEveryContext takes IEnumerable<LedgerDb>"
```

**3. New public type** `Koto.Application.WolverineHandlerFlow` (`Enter`, `Leave`, `EnsureACommandWrites`, the opaque
`Run`). Addition only. `Enter` and `Leave` are for the code Wolverine generates; a hand-written `IUnitOfWork` or storage
of the service may call `EnsureACommandWrites(typeof(MyStorage))` before it saves to get the same refusal.

**4. The in-memory unit of work of Koto.Testing refuses the same commit.**

```csharp
// before: a Wolverine handler that reached the in-memory unit of work committed it in a test,
// and threw on EF Core and Marten
await unitOfWork.CommitAsync();

// after: InvalidOperationException, nothing is stored:
// "Koto: InMemoryUnitOfWork was saved while Wolverine handled OrderPaid, outside the transaction of a command…"
```

## Тексты для README, скилла, руководства миграции

**`src/Koto.Messaging.Wolverine/README.md`, раздел «One road (ADR-042)»** — третий пункт списка и абзац после него:

```markdown
- refuses the write itself. Every Wolverine handler of the service marks its flow, and a `KotoDbContext` or a Marten
  session of `AddKotoMarten` saved in that flow outside the transaction of a command throws
  `InvalidOperationException` before anything is written: "LedgerDb was saved while Wolverine handled AccountRequested,
  outside the transaction of a command…". The command the handler sends through `ICqrsDispatcher` saves as usual.

The start-up check is the early hint, the refusal at the write is the guard:

| What the Wolverine handler does | Start-up check | At the write |
|---|---|---|
| Takes storage by type: directly, through a service, a keyed service (`[FromKeyedServices]`), `IEnumerable<T>`, `Lazy<T>`, `Func<T>` | stops the start | — |
| Saves a `KotoDbContext` or a session of `AddKotoMarten` it reached through a registration with a factory (`AddScoped<IWriter>(sp => …)`) — in `Handle`, in a middleware, in `ToCommandAsync`, after its command | not seen | throws, nothing is written |
| Opens a session from an `IDocumentStore` a factory hid and saves it | not seen | throws, nothing is written |
| Behind a factory, writes with a `DbContext` that does not derive from `KotoDbContext`, a Marten store not added with `AddKotoMarten`, raw Npgsql or Dapper, `ExecuteUpdate` / `ExecuteDelete` / raw SQL, `IDocumentStore.BulkInsertAsync` and other store operations that bypass a session | not seen | not seen |
| Behind a factory, saves while a service it takes is being built (a constructor, the factory itself), or in work it started and did not await, after it returned | not seen | not seen |
| Is a hand-written `MessageHandler<T>` the service adds itself (`opts.AddMessageHandler(...)`, `RegisterStickyMessageHandler(...)`), not a handler Wolverine builds code for | not checked | not marked: not seen |

The last three rows are what nobody checks: keep writes in command handlers.
```

**`src/Koto.Infrastructure.EFCore/README.md`**, к описанию `KotoDbContext`:

```markdown
A `KotoDbContext` is not saved by a Wolverine handler. `SaveChanges` / `SaveChangesAsync` in the flow of one, outside
the transaction of a command it sent, throws before anything is written (ADR-042): the handler sends a command through
`ICqrsDispatcher`, and the command's handler makes the write. Requests, scheduled jobs and tests are not Wolverine
handlers: for them the check is one read and costs nothing.
```

**`src/Koto.EventSourcing.Marten/README.md`**, к `AddKotoMarten`:

```markdown
A session of the store is not saved by a Wolverine handler: `SaveChangesAsync` in the flow of one, outside the
transaction of a command it sent, throws before Marten writes (ADR-042) — the scope's `IDocumentSession` and a session
the handler opened from `IDocumentStore` alike. The handler sends a command through `ICqrsDispatcher`.
```

**`skills/koto/SKILL.md`**, правило 13 «One road», добавить предложение:

```markdown
A Wolverine handler that saves a `KotoDbContext` or a Marten session itself throws at the save (nothing is written),
even when a factory registration hid the storage from the start-up check: move the write into a command.
```

**`docs/migrations/0.4-to-0.5.md`**, «From 0.5.0-preview.9 to preview.10», два пункта:

```markdown
- **A Wolverine handler that saves storage itself throws at the save.** The start-up check follows registrations and did
  not see a service built by a factory, so `AddScoped<IAccountWriter>(sp => new AccountWriter(sp.GetRequiredService<AppDb>()))`
  let a handler write past the unit of work. Now `SaveChanges` / `SaveChangesAsync` of a `KotoDbContext` and the save of
  a Marten session, in the flow of a Wolverine handler and outside the transaction of a command, throw
  `InvalidOperationException` and write nothing. Send a command through `ICqrsDispatcher`; a consumer returns it from
  `ToCommandAsync` and does not write there.
- **The storage check also reads keyed registrations and `IEnumerable<T>`, `Lazy<T>`, `Func<T>`.**
  `Handle(Note note, [FromKeyedServices("ledger")] IAccountWriter writer)` and `Handle(Note note, IEnumerable<AppDb> contexts)`
  started on preview.9 and stop the start now.
```

**`PackageReleaseNotes`** (`src/Directory.Build.props`), одна строка: `A Wolverine handler that saves a KotoDbContext or
a Marten session outside a command throws at the save; the storage check reads keyed registrations and
IEnumerable/Lazy/Func.`

## Чужие файлы

1. **`Koto.slnx`** — после ревью оркестратор отдал мне: фикстуры `Ledger` и `Vaults` добавлены в папку
   `/tests/Fixtures/`.

2. **`CLAUDE.md`** (поток документации), раздел «События», после пункта «Одна дорога (ADR-042)»:

   > Датчик в точке записи: сохранение `KotoDbContext` или сессии Marten в потоке хендлера Wolverine вне транзакции
   > команды — исключение, ничего не записано (`WolverineHandlerFlow`, Koto.Application). Стартовая проверка — ранняя
   > подсказка: читает регистрации по типу, ключевые и `IEnumerable<>`/`Lazy<>`/`Func<>`, фабрику не видит.

3. **`adr/ADR-042-one-road.md`** — ревизия 2026-12-12:

   > Стартовая проверка хранилища в хендлерах Wolverine читает регистрации и не видит сервис, собранный фабрикой
   > (ревью 5, находка 3). Сторож перенесён в точку записи: каждый хендлер Wolverine отмечает свой поток
   > (`WolverineHandlerFlow`), `KotoDbContext` и сессия Marten отказываются сохраняться в нём вне транзакции команды.
   > Проверка остаётся ранней подсказкой. Датчик не видит: `DbContext` не от `KotoDbContext`, сырой Npgsql и Dapper,
   > `ExecuteUpdate`/сырой SQL, `IDocumentStore.BulkInsertAsync` и другие операции хранилища Marten мимо сессии, запись
   > при сборке сервиса и в работе, которую хендлер не дождался. Написанный руками `MessageHandler<T>`
   > (`AddMessageHandler`, `RegisterStickyMessageHandler`) не получает ни отметки, ни стартовой проверки: обе видят
   > только хендлеры, для которых Wolverine генерирует код. Отметка не выключатель: `Leave` гасит только прогон,
   > который ему дали, прогон хендлера знает лишь сгенерированный код, а проверка смотрит сквозь погашенные прогоны
   > до идущего. Хранилище в памяти Koto.Testing отказывает
   > так же, как EF и Marten.

4. **`PLAN.md`**, история `0.5.0-preview.10`: «Датчик в точке записи: сохранение `KotoDbContext` и сессии Marten
   в потоке хендлера Wolverine вне транзакции команды — исключение; стартовая проверка читает ключевые регистрации
   и `IEnumerable`/`Lazy`/`Func` (ревью 5, находка 3).»

5. **Поток Б, `RunningCommand`.** Предлагал гасить попытку при выходе, чтобы `TransactionIsOpen` не оставался
   истиной в захваченной копии потока. По ревью поток Б это уже сделал у себя (`EndAttempt` обнуляет транзакцию
   в `finally` попытки); правок не нужно.

6. **`src/Koto.Testing/Fakes/InMemoryUnitOfWork.cs`** — после ревью оркестратор отдал мне одну строку: сделано, см.
   «Ревью».

## Не сделано и почему

- **Фабричную регистрацию стартовая проверка не видит** — по брифу; её ловит датчик.
- **Чего датчик не видит** (всё это в таблице README выше):
  - `DbContext`, который не наследует `KotoDbContext`; хранилище Marten, добавленное не через `AddKotoMarten`; сырой
    Npgsql, Dapper; `IDocumentStore.BulkInsertAsync` и другие операции хранилища Marten мимо сессии (ревью, М1);
  - написанный руками `MessageHandler<T>` (`AddMessageHandler`, `RegisterStickyMessageHandler`): ни отметки, ни
    стартовой проверки (ревью, М2);
  - `ExecuteUpdate` / `ExecuteDelete` / `ExecuteSql…` на `KotoDbContext` и сырой SQL на соединении сессии: это не
    `SaveChanges`;
  - запись при сборке сервиса, который берёт хендлер (конструктор сервиса, фабрика контейнера): Wolverine собирает
    сервисы до первой строки кода хендлера, раньше отметки. Сам класс хендлера собирается внутри отметки. Закреплено
    тестом `The_handler_is_built_inside_the_mark_and_the_services_it_takes_before_it`. Поставить кадр раньше сборки
    сервисов кодогенерация JasperFx не даёт: недостающие кадры-создатели она вставляет в начало метода;
  - работу, которую хендлер запустил и не дождался, после его конца; поток с намеренно подавленным
    `ExecutionContext`.
- **Тест на `[Transactional]` / саги Wolverine поверх хранилища Koto** не писал: следствие правила, отдельной дороги
  в Koto для них нет (ADR-042).
- **`tests/Koto.Testing.Integration.Tests` и `src/Koto.Testing.Integration`** не менял: `CompileWolverineHandlersOnStart`
  собирает код хендлеров вместе с новым кадром без правок, существующие 17 тестов зелёные.

## Ревью

Ревью: `/Users/ivan/source/koto/docs/koto-review-2026-12/round5/reviews/write-sensor.md` (Opus, «принять после
исправлений»: блокеров 0, важных 1, мелочей 3). Сначала слил `fix/review-2026-12` (потоки В, Д, Ж) — без конфликтов:
в двух моих тестовых `csproj` импорт `tests/Shared/DockerTests.props` потока Ж встал рядом с моими `ProjectReference`.

| Замечание | Ответ |
|---|---|
| **В1.** Публичные `Enter()`/`Leave()` — выключатель датчика: `WolverineHandlerFlow.Leave()` в хендлере, и запись проходит; во вложенном вызове лишний `Leave()` снимает отметку и с внешнего хендлера | **Исправлено** (форма `Leave` после перепроверки стала строже — см. «Перепроверка»). `Enter(Type)` возвращает `WolverineHandlerFlow.Run` — публичный класс без публичных членов и без публичного конструктора; `Leave(Run run)` гасит только переданный прогон и убирает его из потока, только если он в нём текущий. Сгенерированный код держит прогон в локальной `kotoWolverineHandlerRun`. Хендлеру достать прогон своего потока неоткуда: единственный прогон, который он может погасить, — тот, что сам завёл лишним `Enter`, и после его `Leave` поток возвращается к прогону хендлера. Тесты: `Leaving_a_run_that_is_not_the_handlers_does_not_take_the_handler_out_of_its_flow` (свой лишний прогон, прогон другого потока, уже погашенный прогон — отметка хендлера на месте), `A_handler_cannot_leave_its_own_flow` (из настоящего хендлера, `Leave` дважды). Проба ревьюера `kind: leave` под новым API вошла в набор на обоих хранилищах: хендлер `LeavesThenWrites` в фикстурах `Ledger` и `Vaults`, тест `A_handler_that_leaves_a_run_of_its_own_before_it_saves_writes_nothing` — исключение датчика, строки нет. Мутация «`Leave` гасит текущий прогон» (поведение до ревью) роняет все четыре теста |
| **М1.** `IDocumentStore.BulkInsertAsync` и другие операции хранилища Marten мимо сессии не видны | Не чинил, как и предложено. Строка добавлена в таблицу README (раздел «Тексты»), в текст ревизии ADR-042 («Чужие файлы», п. 3) и в «Не сделано» — для потока Е |
| **М2.** Ручной `MessageHandler<T>` (`AddMessageHandler`, `RegisterStickyMessageHandler`) не отмечается и не проверяется при старте | Строка добавлена туда же: таблица README, ревизия ADR-042, «Не сделано». В коде — предложение в XML-доке `StorageInWolverineHandlersCheck` |
| **М3.** `KeyOf` не учитывает `FromKeyedServicesAttribute.LookupMode` | **Исправлено, несколько строк.** `KeyOf(parameter, inherited)`: `InheritKey` — ключ текущего шага обхода (у параметра хендлера его нет), `[FromKeyedServices(null)]` и параметр без атрибута — без ключа. Тесты в `StorageInWolverineHandlersTests`: `ShipsAtTheStorageDesk` (сервис под ключом берёт писателя «под своим ключом»; до правки проверка его не видела), `StampsAtTheLogBooth` (то же под ключом, где писатель безвреден, а регистрация без ключа пишет; до правки — ложная остановка старта), `StampsInTheArchive` (`[FromKeyedServices(null)]` в ключевом сервисе читает регистрацию без ключа). До правки: `Failed: 2, Passed: 22, Total: 24` |
| **Подозрение:** текст исключения в сервисе, где команда идёт без `AddTransactionBehavior()`, а её хендлер сам сохраняет `DbContext` | Стартовые проверки такую конфигурацию не пускают: `AddKotoEFCore` и `AddKotoMarten` регистрируют `IUnitOfWork`, а `IUnitOfWork` без `AddTransactionBehavior()` — ошибка старта (`BuiltInStartupChecks.cs`: «an IUnitOfWork is registered, but commands do not run in a transaction…»). Текст не менял |
| **Подозрение:** паритет `InMemoryUnitOfWork` | **Сделано** (оркестратор отдал мне одну строку): `InMemoryUnitOfWork.CommitAsync` после `CommandTransaction.EnsureTheCommandCommits()` зовёт `WolverineHandlerFlow.EnsureACommandWrites(typeof(InMemoryUnitOfWork))`; остальное в файле не тронуто. Тесты `tests/Koto.Testing.Tests/InMemoryWolverineHandlerTests.cs`: коммит в потоке хендлера Wolverine — исключение с тем же текстом, ничего не сохранено; команда, отправленная из такого потока, коммитит; вне хендлера коммит руками работает как раньше. Без строки первый тест красный |
| Фикстур нет в `Koto.slnx` | Добавил обе строки (`Ledger`, `Vaults`) — оркестратор отдал мне |
| Шов с потоком Б: устаревший `TransactionIsOpen` в захваченном потоке уже закрыт у Б (`EndAttempt`) | Предложение из «Чужих файлов», п. 5, снято |

Ломающее изменение после ревью одно, к пункту 3 раздела «Ломающие изменения»: `WolverineHandlerFlow.Enter` возвращает
`Run`, `Leave` его принимает. В опубликованных версиях этого типа не было, для потребителей это часть того же
добавления.

## Перепроверка

Раздел «Перепроверка» того же ревью: М1–М3 и паритет хранилища в памяти приняты, В1 возвращён.

**В1-повтор.** `Enter a`, `Enter b`, `Leave(a)`, `Leave(b)` возвращали в поток погашенный `a`, и проверка молчала.
Причина шире одной последовательности: `Leave` и гасил прогон, и переставлял поток, а проверка смотрела только на
верхний прогон. Любая перестановка потока — место, где порядок вызовов что-то решает.

Исправление строже предложенного (правило оркестратора: никакая последовательность `Enter`/`Leave` внутри хендлера не
ослабляет датчик):

- `Leave(run)` только гасит переданный прогон. Поток он больше не трогает.
- Проверка и `Enter` идут от прогона потока вверх по `Outer` до первого идущего (`Going`) — тот самый цикл ревьюера,
  но на чтении, а не на выходе.

Почему этого достаточно. Прогон хендлера знает только сгенерированный код, значит код хендлера его не погасит. `Enter`
ставит новый прогон на ближайший идущий, поэтому прогон хендлера остаётся в цепочке любого прогона, заведённого внутри
него. Проверка находит его, сколько бы своих прогонов над ним ни завели и в каком бы порядке ни погасили. Вариант
ревьюера (пропускать погашенные при возврате в `Leave`) оставлял ещё одну дыру, которую его проба не трогает: прогон,
погашенный в ожидаемом методе (`await LeaveElsewhereAsync(own)`), остаётся в потоке хендлера погашенным — запись
`AsyncLocal` из `async`-метода наружу не выходит — и проверка снова молчит. Эта последовательность теперь в тестах.

Тесты (все красные без правки, зелёные с ней):

| Тест | Что проверяет | Без правки |
|---|---|---|
| `Two_runs_left_out_of_order_do_not_take_the_handler_out_of_its_flow` (`WolverineHandlerFlowTests`) | проба ревьюера `Two_runs_left_out_of_order`, без хоста; плюс после `Leave` прогона хендлера запись снова разрешена | красный |
| `A_handler_cannot_leave_its_own_flow` — теория, 4 строки | проба ревьюера `In_a_handler` на настоящем хендлере: `Twice`, `OutOfOrder`, `InAnAwaitedMethod`, `AndOneMoreAfterThat` | красные 3 из 4 (`Twice` закрыт прошлой правкой) |
| `A_handler_that_leaves_a_run_of_its_own_before_it_saves_writes_nothing` (EF и Marten) | хендлер `LeavesThenWrites` фикстур `Ledger` и `Vaults` проходит все четыре последовательности подряд и пишет в настоящее хранилище: исключение датчика, строки нет | красный на обоих (мутация) |
| `A_run_that_is_over_is_not_kept_by_the_next_one` | новый прогон не держит погашенный (цепочка не растёт в потоке, который захватил таймер повтора) | красный, если `Enter` берёт `Current.Value` как есть |

До правки: `WolverineHandlerFlowTests` — `Failed: 4, Passed: 20, Total: 24`.

Цена: проверка вне хендлера по-прежнему одно чтение `AsyncLocal`; в хендлере — цикл длиной в глубину вложенных
`InvokeAsync` (обычно 1). `Leave` стал одним присваиванием.

**Слияние `fix/review-2026-12` (`e8e8c2a`)** — без конфликтов, коммит `a9068b7`. Шов с потоком Б цел: я читаю только
`RunningCommand.TransactionIsOpen`, у Б он теперь `Holder(Live) is not null`. Тесты шва на слитом дереве зелёные:
`The_command_a_handler_sends_saves_and_the_handler_around_it_does_not`,
`A_handler_invoked_from_inside_a_command_does_not_save`,
`The_handler_of_a_message_a_command_handed_to_Wolverine_is_not_inside_that_command`, на хранилище —
`A_handler_that_saves_after_its_command_keeps_the_command_and_loses_the_save`. Новое правило Б «шаг сообщения не идёт
внутри другого шага» моих тестов не задело. Сага (`samples/Bonus`, консьюмеры и задачи) под датчиком работает:
`Bonus.Tests` 138 с Docker.

**Два исключения на записи в `ToCommandAsync`** друг другу не противоречат, срабатывает ровно одно, и оба говорят одно
и то же — ничего не записано, верни команду:

| Что сделал `ToCommandAsync` | Кто отказывает | Текст | Тест |
|---|---|---|---|
| `IUnitOfWork.CommitAsync()` (EF, Marten, память) | поток Б: `CommandTransaction.EnsureTheCommandCommits()` — первая строка `CommitAsync`, до сохранения | «a unit of work committed while `<Consumer>`.ToCommandAsync ran… Return the command instead of sending it» | Б: `A_commit_inside_ToCommandAsync_throws_and_nothing_of_the_message_commits` |
| сохранил `DbContext` или сессию Marten сам, мимо единицы работы | датчик: `KotoDbContext.SaveChanges*` / слушатель Marten | «`<Storage>` was saved while Wolverine handled `<Event>`, outside the transaction of a command… returns the command from ToCommandAsync» | мой: `A_consumer_that_saves_in_ToCommandAsync_writes_nothing_and_consumes_nothing` (EF и Marten) |

Порядок закреплён кодом: во всех трёх единицах работы проверка Б стоит раньше сохранения (`EfCoreUnitOfWork.cs:91`
против `SaveChangesAsync` на 133-й строке, `MartenUnitOfWork.cs:308`, `InMemoryUnitOfWork.cs:219` и моя строка сразу
за ней), поэтому до датчика коммит единицы работы в `ToCommandAsync` не доходит. Исключение Б точнее (называет
консьюмера), моё закрывает то, чего Б не видит, — сохранение без единицы работы. Оба теста на слитом дереве зелёные.

## Перепроверка 2

Раздел «Перепроверка 2» того же ревью: В1-повтор закрыт, осталась В1-цепочка.

**В1-цепочка.** Прогон, вошедший в потоке, захваченном у ещё идущего прогона, держал его через `Outer` навсегда, тот —
предыдущий, и так по прогону на сообщение. Проба ревьюера воспроизводится: 9 999 живых из 10 000.

**Форма ревьюера закрывает не всё.** `outer.Outer = Going(outer.Outer)` сжимает один уровень, и этого хватает, только
когда перекрывается ровно один прогон. Если в момент входа идут два хендлера и больше, `Outer` второго сверху больше
никто не трогает, и цепочка растёт так же. Проверил его правку на своих тестах: перекрытие 1 — зелёный, 2 и 5 —
красные (`found 9998`, `found 9995`), оба теста на хосте красные (`found 300`, `found 299`).

**Что сделано.** `Enter` сжимает всю цепочку идущих прогонов, а не один уровень:

```csharp
var outer = Going(Current.Value);
for (var run = outer; run is not null; run = run.Outer)
    run.Outer = Going(run.Outer);          // каждый идущий — на ближайший идущий над ним
return Current.Value = new Run(message, outer, RunningCommand.TransactionIsOpen);
```

Свойство: прогон держит только те прогоны, что шли в момент его входа, то есть не больше, чем хендлеров идёт
одновременно. От числа обработанных сообщений это не зависит. Семантика прежняя: погашенный прогон снова не пойдёт,
поэтому «ближайший идущий» тот же. Два потока, сжимающие одну цепочку одновременно, оба пишут прогон выше по цепочке —
`Going` этого достаточно. Цена: цикл длиной в число идущих над новым прогоном хендлеров, обычно 0 или 1.

Граница свойства, честно: прогон, который уже кончился, свою цепочку больше не сжимает. Поток, который его захватил,
держит и те прогоны, что шли при его последнем сжатии, пока сам жив. Это тоже не больше одновременно идущих, но при
всплеске (исчерпанный пул потоков, сотни хендлеров разом) столько и останется до конца этого потока.

Тесты (`WolverineHandlerFlowTests`):

| Тест | Что проверяет | Без правки | С формой ревьюера |
|---|---|---|---|
| `Runs_that_overlap_are_not_kept(1)` | проба ревьюера `Overlapping_runs_are_not_kept`, 10 000 прогонов, без хоста | 9 999 живых | зелёный |
| `Runs_that_overlap_are_not_kept(2)`, `(5)` | то же, когда одновременно идут 2 и 5 прогонов | 9 998, 9 995 | красные |
| `The_handlers_of_a_poller_are_not_kept(1)`, `(2)` | проба ревьюера `In_a_host` на настоящем Wolverine: хендлер запускает следующее сообщение `Task.Run(() => bus.InvokeAsync(next))` и не ждёт; 300 сообщений | 300, 299 | красные |

Тест на хосте считает живые прогоны через слабые ссылки, без отражения. Прогон хендлера тест взять не может, поэтому
каждый хендлер заводит свой прогон поверх: он держится той же цепочкой. Перекрытие в нём точное: хендлер запускает
следующее сообщение, когда хендлер на `Overlap` позади закончился целиком. Первая версия полагалась на время, и под
нагрузкой `scripts/test-fast.sh --all` мигала (18–36 живых при пороге 10, один раз 299): пул потоков отставал, шли разом
почти все хендлеры, и цепочка законно держала их. После правки теста — восемь прогонов `test-fast.sh --all` подряд
зелёные.

**Нужен ли такой же тест через `await` и вложенный `InvokeAsync`.** Нет, проверил пробой и удалил её: хендлер 300 раз
подряд делает `await bus.InvokeAsync(inner)`, внутренний вкладывает ещё три уровня. Без правки в `Enter` проба зелёная:
живых погашенных прогонов нет. Причина — запись `AsyncLocal` из ожидаемого метода в поток внешнего хендлера не
возвращается, каждый вложенный прогон встаёт на внешний, а не на предыдущий вложенный. Цепочку строит только вход в
потоке, захваченном изнутри прогона, который кончится позже: `Task.Run`, таймер, `InvokeAsync` без ожидания. Тест,
который не бывает красным, в набор не добавлял.

**Слияние `fix/review-2026-12` (`d472776`)** — без конфликтов, коммит `86aa23b`.
