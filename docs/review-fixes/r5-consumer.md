# Раунд 5, поток consumer (Б): отметка консьюмера и состояние потока команды

Ветка `fix/rv5-consumer` от `fix/review-2026-12` (`52b1e3b`). Бриф: `fix5-briefs/consumer.md`, задание владельца:
`fix5-briefs/owner-round5.md` (находка 1, «цена команды»). Источник: `review5/reports/review5-runtime.md` (§3 находка 1,
мелочь 3, идеи 1–2), `review5/reports/review5-core.md` (§3, идея 4), проба `review5/probes/review5-runtime/new5/N5`.

| Коммит | Что |
|---|---|
| `3ca124f` | Находка 1 и мелочь 3: отметка только в транзакции попытки команды, любой другой коммит в потоке консьюмера — исключение; одно состояние потока в одном `AsyncLocal`; тесты |
| `902a7af` | Цена команды: диспетчер передаёт вызов аргументами, без замыкания на каждую отправку |
| `cc14650` | Консьюмер, вызванный внутри команды, не прячет эту команду: его команда остаётся вложенной |
| `f71c18a` | По замечаниям оркестратора: пометка потока живёт в шаге — `OnlyTheCommandCommits` выполняет шаг и завершает его поток; отметка перестаёт действовать вместе с отправкой |

## Сделано

### 1. Отметку «обработано» больше не уносит чужой коммит

**Причина.** `ConsumedMessageMark` писал отметку в любую транзакцию единицы работы, которая коммитилась в потоке, пока
шёл `SendAsync`. Запрет `EnsureTheCommandCommits` действовал только при открытой транзакции попытки. Behavior сервиса,
стоящий перед `TransactionBehavior`, коммитил в своём scope до открытия транзакции и уносил отметку. Команда падала,
`ReleaseAsync` ничего не удалял, повтор получал `AlreadyProcessed`.

**Исправление.** Датчик стоит там, где начинается любой коммит: `CommandTransaction.EnsureTheCommandCommits()`. Его
зовут все три единицы работы (EF Core, Marten, в памяти), сигнатура не изменилась. Консьюмер сообщает потоку, что в нём
идёт сообщение, новым публичным членом `CommandTransaction.OnlyTheCommandCommits(consumer, commandSent, step)`. Он
помечает поток, выполняет шаг и в `finally` завершает поток: пометка не переживает шаг и не попадает в поток
вызывающего.

| Шаг консьюмера | Что коммитит в потоке | Иначе |
|---|---|---|
| `ToCommandAsync` (`commandSent: false`) | ничего | исключение «a unit of work committed while X.ToCommandAsync ran…» |
| отправка команды (`commandSent: true`) | только попытка команды, коммитом `TransactionBehavior` | до транзакции команды — исключение «…committed while X was sending its command Y, outside the command's transaction…»; внутри неё — прежнее исключение о коммите в середине команды |

Исключение бросается в начале `CommitAsync`, до сохранения и до обработчиков доменных событий: побочный коммит не
пишет ничего. Участник `ConsumedMessageMark` остался прежним: до него теперь доходит только коммит попытки. Проверка
«коммит внутри `ToCommandAsync`» переехала из участника в датчик, поэтому теперь работает и с единицей работы в памяти
(`Koto.Testing`), которая участников не зовёт.

Текст нового исключения:

> Koto: a unit of work in this flow committed while Parcels.OrderAParcel was sending its command OrderParcelCommand,
> outside the command's transaction. A consumer's message commits once, in the transaction of its command: that commit
> carries the mark "consumed", so the work and the mark are saved together or not at all, and a retry of the message
> repeats nothing. One unit of work per message: a write of a pipeline behavior or a scope of its own (an audit row)
> belongs to the command. A domain event handler writes it in the command's transaction; a write that must survive a
> rollback is the command's outcome: return a success that says what happened.

### 2. Текст о побочном коммите внутри команды (мелочь 3)

Было: `IUnitOfWork.CommitAsync was called by WithSideCommit while the transaction of WithSideCommit is open` — называло
хендлер, хотя коммитила единица работы другого scope. Стало:

> Koto: a unit of work in this flow committed while the transaction of WithSideCommit is open (WithSideCommit was
> running). The transaction commits when the handler returns a success and rolls back on a refusal
> (TransactionBehavior); a commit in the middle, also by a unit of work of another scope, would commit a part of the
> command on its own. Return the result instead. An audit row written in a scope of its own has its place in the
> command: a domain event handler writes it in the command's transaction, and a write that must survive a refusal
> belongs to a success: return an outcome that says what happened, and let the endpoint answer it with the refusal.

В скобках — что исполнялось в потоке (команда или обработчик доменного события), а не «кто вызвал».

### 3. Одно состояние потока в одном `AsyncLocal`

`RunningCommand` (`CQRS/NestedCommandException.cs`) хранит один объект `Flow`: что исполняется (команда или обработчик
события), транзакция попытки и счётчик исходящих вызовов, сообщение консьюмера. Диспетчер кладёт объект в `AsyncLocal`
один раз на команду. `TransactionBehavior` и `DomainEventDispatcher` меняют его поля на месте, второго присваивания
`AsyncLocal` на попытку нет. Датчики работают как раньше: вложенная команда, коммит из хендлера, счётчик исходящих
вызовов, 1102–1104.

Шов с потоком Г сохранён: `RunningCommand.TransactionIsOpen`, internal, тот же смысл — «в этом потоке команда держит
транзакцию» (истинно от `BeginTransactionAsync` попытки до конца её коммита или отката, включая обработчики событий).

Изменение на месте требует одного правила, иначе объект делили бы посторонние. **Поток, чей владелец закончил, закрыт**
(`Flow.Over`): задача, запущенная внутри команды и пережившая её, видит «ничего не исполняется» и при надобности
заводит свой объект, а не меняет чужой. Раньше такая задача навсегда видела имя команды и её открытую транзакцию.

### 4. Диспетчер без замыкания

Объект `Flow` стоит 48 Б там, где имя команды не стоило ничего, поэтому путь без behaviors после слияния вырос на 48 Б.
`RunCommand` и `Observe` получали вызов как `Func<Task<TResponse>>`: замыкание и делегат, 112 Б на каждую отправку.
Теперь инвокер и запрос идут аргументами (`Invoker<TRequest, TResponse>`), поведение то же.

## Замер: цена команды

BenchmarkDotNet ShortRun, `Program.cs` из `bench-before`, пакеты ветки в своём фиде, кэш NuGet изолирован
(`round5/consumer/bench-after`, логи `round5/consumer/logs/`). «До» — `round5/logs/bench-before-run{1,2}.log` (`52b1e3b`).

| Метод | Ревью 4 | До (`52b1e3b`) | После п. 3 (`3ca124f`) | После (`cc14650`) |
|---|---|---|---|---|
| `Dispatcher_Log_Validate_Tx_*`, аллокации | 2 816 Б | 2 936 Б | 2 864 Б | **2 752 Б** |
| `Dispatcher_NoBehaviors`, аллокации | 1 096 Б | 1 096 Б | 1 144 Б | **1 032 Б** |
| `Dispatcher_Log_Validate_Tx_*`, время | 540–576 нс | 538–591 нс | 521–531 нс | 540–569 нс (прогон 1), 549–553 нс (прогон 3); зашумлённые прогоны 2 и 4: 602–691 нс |
| `Dispatcher_NoBehaviors`, время | — | 177–178 нс | 183 нс | 174–193 нс |
| `DirectHandler` (база прогона) | — | 34–35 нс / 320 Б | 36 нс / 320 Б | 35–37 нс / 320 Б |

- **Аллокации детерминированы, цель достигнута:** 2 752 Б против предела 2 816 Б, на 184 Б меньше, чем «до». Откуда:
  второе присваивание `AsyncLocal` (`ExecutionContext` 40 Б и карта на два значения 48 Б) и объект `Attempt` 32 Б ушли,
  пришёл `Flow` 48 Б (−72 Б); замыкание 48 Б и делегат 64 Б ушли (−112 Б). Путь без behaviors тоже стал дешевле.
- **Время:** четыре прогона «после» шли при средней нагрузке машины 28–85 (параллельные потоки раунда гоняли тесты).
  Два прогона с малым разбросом (1 и 3) дали 540–569 и 549–553 нс: в пределе 576 нс и не хуже «до». В двух других
  разброс внутри прогона до ±2 700 нс, их цифры (602–691 нс) — шум нагрузки, а не цена кода: аллокации в них те же.
  По коду путь стал короче (минус одно присваивание `AsyncLocal`, минус вызов делегата). Время стоит подтвердить замером
  оркестратора «после» на разгруженной машине: пакеты и папка готовы, команда
  `cd round5/consumer/bench-after && dotnet run -c Release -- --filter '*PipelineBench*'`; логи моих прогонов —
  `round5/consumer/logs/bench-after-run{1..4}.log`, промежуточный — `bench-mid-run1.log`.

## Критерии приёмки

| Критерий | Доказательство |
|---|---|
| 1. Тест по пробе N5 на EF и Marten, красный без исправления | `Koto.Messaging.Wolverine.Postgres.Tests/OneRoad/SideCommitInTheConsumersFlowTests.A_behavior_that_commits_before_the_commands_transaction_throws_and_the_retry_does_the_work` и одноимённый в `Koto.EventSourcing.Marten.Tests/SideCommitInTheConsumersFlowTests`. Конвейер `AddLoggingBehavior().AddBehavior(audit).AddTransactionBehavior()`, аудит коммитит в своём scope, команда падает один раз. До исправления (EF): `Expected …Runs… to be 2, but found 1`, `Expected CountParcelsAsync(db, label) to be 1L, but found 0L`, нет текста исключения. Marten: `Runs … found 1`, `Balance to be 6, but found 10`. После: исключение с текстом, строки аудита нет, команда выполнена дважды (сбой и успех), работа записана один раз, отметка стоит |
| 2. Коммит в потоке консьюмера вне попытки — исключение с понятным текстом | Те же два теста на Postgres; без базы: `Koto.Messaging.Wolverine.Tests/OneCommitPerMessageTests` (8 тестов: один коммит на сообщение; behavior перед транзакцией — исключение, событие не отмечено, следующая доставка делает работу; команда из `ToCommandAsync` не коммитит; после сообщения поток не консьюмера; консьюмер внутри команды; задача, пережившая шаг, свободна и отметку не несёт) и `Koto.Application.Tests/CommandFlowTests` (13 тестов) |
| 2а. Пометка не переживает шаг (замечания оркестратора) | См. «Ревью»: пять тестов, красные без правки, три мутации |
| 3. Отметка едет с попыткой, которая закоммитила; прежние гарантии зелёные | EF: `SideCommitInTheConsumersFlowTests.A_command_that_loses_a_race_at_commit_is_repeated_and_its_mark_commits_with_the_attempt_that_wins` (триггер даёт `40001` на COMMIT после записи отметки; команда выполнена дважды в одной доставке, отметка одна). Marten: `MartenWithWolverineTests.A_consumer_whose_command_loses_a_version_race_once_deposits_exactly_once` (теперь считает доставки: одна). Все прежние: `Koto.Messaging.Wolverine.Postgres.Tests` 77/77, `Koto.EventSourcing.Marten.Tests` 52/52, `Koto.Infrastructure.EFCore.Tests` 67/67, `Koto.Messaging.Wolverine.Tests` 59/59 (с Kafka) |
| 4. Один `AsyncLocal`, замер, не дороже ревью 4 | Таблица выше: 2 752 Б ≤ 2 816 Б; время — см. оговорку о нагрузке |
| 5. Шов `RunningCommand.TransactionIsOpen` сохранён | `NestedCommandException.cs`, `RunningCommand.TransactionIsOpen`: internal static bool, смысл прежний |
| 6. Текст о побочном коммите называет единицу работы потока | `CommandFlowTests.A_commit_of_another_scope_inside_the_command_says_a_unit_of_work_of_the_flow_committed`; обновлены проверки текста в `CommitInTheHandlerTests` (EF), `SaveInsideTheCommandTests` (Marten), `InMemoryFailedCommitTests` (в памяти) |

Мутации, которые я проверил сам: без правила «закрытый поток никто не меняет» падает
`CommandFlowTests.Two_flows_that_outlive_one_command_do_not_see_each_other` (`NestedCommandException: Charge was sent from
inside OnRang`); без переноса `Running` в поток консьюмера падает
`OneCommitPerMessageTests.A_consumer_invoked_inside_a_command_does_not_send_its_command`.

## Решил сам

- **Датчик в `EnsureTheCommandCommits()`, а не в участнике коммита.** Исключение раньше любой записи, одно место для
  трёх единиц работы и для своей единицы работы сервиса (рецепт Н5-3), одинаково в памяти и на базе.
- **Публичный член, а не `InternalsVisibleTo`.** `CommandTransaction.OnlyTheCommandCommits<T>(string consumer, bool
  commandSent, Func<Task<T>> step)` — в том же классе, через который пакеты уже говорят с состоянием потока
  (`CountOutgoingCall` — Observability, `EnsureTheCommandCommits` — единицы работы). Friend-сборка спрятала бы связь
  версий пакетов. Оркестратор член принял и попросил форму с шагом (см. «Ревью»).
- **Отметка осталась в `AsyncLocal` пакета Messaging**, в общий объект потока не переехала: `Koto.Application`
  пришлось бы держать непрозрачную ссылку на объект инфраструктуры. На пути HTTP-команды этого `AsyncLocal` нет.
- **Вне потока консьюмера правило не менял.** Behavior перед `TransactionBehavior`, который коммитит в своём scope в
  HTTP-запросе, по-прежнему разрешён: решение владельца говорит о потоке консьюмера, отметки там нет. Закреплено тестом
  `CommandFlowTests.The_consumers_flow_ends_with_the_async_method_that_started_it`.
- **Поток, переживший команду, видит «ничего не исполняется».** Следствие изменения на месте; заодно закрывает утечку
  имени команды в не дождавшиеся задачи.
- **Замыкание в диспетчере убрал**, чтобы уложиться в предел по аллокациям и не удорожить путь без behaviors.
- **Тест гонки на Marten исправлен.** `DepositHandler` коммитил «соперника» внутри потока команды. С раунда 4 это
  исключение, и тест проходил через повтор Wolverine, а не через повтор команды: счётчик доставок показал 2. Соперник
  перенесён в свой поток (`ExecutionContext.SuppressFlow` + `Task.Run`), тест проверяет одну доставку.
- **Фикстура `tests/Fixtures/Parcels/Audited.cs`** — новый файл в общей сборке фикстур (событие, консьюмер, команда,
  behavior аудита), существующие файлы фикстуры не тронуты.

## Ломающие изменения

**1. A commit of a unit of work in a consumer's flow, outside an attempt of the consumer's command, throws.**

```csharp
// Before: allowed. The audit commit carried the consumer's mark "consumed"; if the command then failed,
// the retry was skipped and the work was lost.
public sealed class AuditBehavior<TRequest, TResponse>(IServiceScopeFactory scopes) : IPipelineBehavior<TRequest, TResponse>
{
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
    {
        await using var audit = scopes.CreateAsyncScope();
        audit.ServiceProvider.GetRequiredService<IRepository<AuditRow, AuditRowId>>().Add(AuditRow.Of(request));
        await audit.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);   // throws in a consumer's flow now
        return await next();
    }
}

// After: the audit row is written in the command's transaction, by a domain event handler.
public sealed class AuditTheOrder(IRepository<AuditRow, AuditRowId> audit) : IDomainEventHandler<ParcelOrdered>
{
    public Task<AppResult> HandleAsync(ParcelOrdered ordered, CancellationToken ct)
    {
        audit.Add(AuditRow.Of(ordered));
        return Task.FromResult(AppResult.Ok);
    }
}
// A record that must survive a refusal is the command's outcome: the command returns a success that says what happened.
```

**2. A command sent from `ToCommandAsync` throws with the in-memory unit of work of `Koto.Testing` as well** (before
only EF Core and Marten refused it), and the exception comes at the start of the commit, before any domain event handler.

**3. Exception texts.** Tests that match them need the new wording.

```text
Before: Koto: IUnitOfWork.CommitAsync was called by OpenTwoTickets while the transaction of OpenTwoTickets is open. …
After:  Koto: a unit of work in this flow committed while the transaction of OpenTwoTickets is open (OpenTwoTickets was running). …

Before: Koto: a command committed while Parcels.SplitAParcel.ToCommandAsync ran. …
After:  Koto: a unit of work committed while Parcels.SplitAParcel.ToCommandAsync ran. …
```

**4. A task that outlives its command no longer sees it.** After the command returns, such a task gets `null` from
`CommandTransaction.CountOutgoingCall()` and may send a command (before: `NestedCommandException` forever).

**5. New public member:**

```csharp
public static Task<T> CommandTransaction.OnlyTheCommandCommits<T>(string consumer, bool commandSent, Func<Task<T>> step)
```

It runs a step of a consumer's message. While the step runs, only an attempt of the consumer's command commits in its
flow (`commandSent: true`), or nothing does (`commandSent: false`, the consumer computes the command). The rule ends
with the step. `IntegrationEventConsumerBase` calls it; a service needs it only for a consumer base class of its own.

## Тексты для README, скилла, руководства миграции

**`src/Koto.Messaging.Wolverine/README.md`, section on consumers (after the paragraph about the mark):**

> One unit of work per message. While a consumer handles an event, only its command commits: the commit of
> `TransactionBehavior` carries the mark "consumed", so the work and the mark are saved together or not at all. Any other
> commit of a unit of work in the consumer's flow throws `InvalidOperationException` before it writes anything: a command
> sent from `ToCommandAsync` instead of returned, or a pipeline behavior registered before `AddTransactionBehavior()` that
> commits in a scope of its own (an audit row). Put such a write into the command: a domain event handler writes it in the
> command's transaction; what must survive a refusal is the command's outcome.

**`src/Koto.Application/README.md`, next to `CommandTransaction` / the recipe of a hand-written unit of work:**

> A unit of work calls `CommandTransaction.EnsureTheCommandCommits()` first thing in `CommitAsync`. It throws when the
> commit is not the one `TransactionBehavior` makes for the command whose transaction is open in this flow (a commit
> from the handler, from a domain event handler, from a unit of work of another scope), and, in the flow of a consumer's
> message, for any commit outside an attempt of the consumer's command. A consumer of messages runs its two steps
> through `CommandTransaction.OnlyTheCommandCommits(consumer, commandSent, step)`: computing the command
> (`commandSent: false`, nothing commits) and sending it (`commandSent: true`, only an attempt of that command commits).
> The rule holds while the step runs and ends with it. `IntegrationEventConsumerBase` does it for you.

**Skill (`skills/koto`), consumers / sagas reference, one line in the rules of a consumer:**

> A consumer's message commits once, with its command. Never commit a second unit of work in the consumer's flow (a
> behavior before `AddTransactionBehavior()`, a scope of your own): it throws. Audit rows go into a domain event handler;
> a record that must survive a refusal is the command's outcome.

**`docs/migrations/0.5.0-preview.9-to-0.5.0-preview.10.md`:** the section "Ломающие изменения" above, items 1–5, as is.

**ADR-042 / ADR-037, revision note (Russian, for the ADR):**

> Ревизия 2026-12-12 (раунд 5): отметка «обработано» пишется только в транзакцию попытки команды консьюмера. Любой
> другой коммит единицы работы в потоке консьюмера — исключение в начале коммита (`EnsureTheCommandCommits`): пока
> считается команда (`ToCommandAsync`) не коммитит никто, пока она отправляется — только её попытка. Консьюмер
> выполняет оба шага через `CommandTransaction.OnlyTheCommandCommits(consumer, commandSent, step)`: правило действует,
> пока идёт шаг, и кончается вместе с ним.

**`PackageReleaseNotes` / `PLAN.md`, one line:**

> Consumer: the mark "consumed" is written only in the transaction of an attempt of the consumer's command; any other
> commit of a unit of work in the consumer's flow throws. The state of a command's flow is one object in one
> `AsyncLocal` (2 936 B → 2 752 B per transactional command).

## Чужие файлы

- `tests/Koto.Testing.Tests/InMemoryFailedCommitTests.cs:88` — **поправил одну строку**: проверка текста исключения
  (`*IUnitOfWork.CommitAsync was called by WriteTwoNotes*` → `*a unit of work in this flow committed while the
  transaction of WriteTwoNotes is open*`). Файл не закреплён ни за одним потоком, без правки быстрый прогон красный.
- `tests/Fixtures/Parcels/Audited.cs` — новый файл в общей фикстуре (см. «Решил сам»).
- `src/Koto.Application/IUnitOfWork.cs`, XML-док `ICommitParticipant` (не мой файл, не правил). Предлагаю добавить в
  конец `<summary>`: `In the flow of a consumer's message the only commit that reaches a participant is the commit of an
  attempt of the consumer's command: any other commit throws before it starts (CommandTransaction.EnsureTheCommandCommits).`
- Потоку Г: шов на месте. Два следствия нового хранения: в `ToCommandAsync` и в behavior перед транзакцией
  `TransactionIsOpen == false` (как и раньше); в задаче, пережившей команду, теперь тоже `false` (раньше оставалось
  `true` навсегда).

## Не сделано и почему

- **Запись мимо единицы работы** в потоке консьюмера (`DbContext.SaveChangesAsync()` или `session.SaveChangesAsync()` в
  своём scope из behavior) этот датчик не видит: участников такой коммит не зовёт и отметку не несёт, работа не
  теряется, но строка аудита переживает откат и повторяется при повторе сообщения. Это датчик записи потока Г.
- **Своя единица работы, которая зовёт участников коммита, но не `EnsureTheCommandCommits()`**, остаётся без датчика.
  Рецепт в README требует вызова; проверить это библиотека не может.
- **Вторая команда в потоке консьюмера.** Обёртка над `ICqrsDispatcher` в сервисе может отправить свою команду до
  команды консьюмера или после неё. Коммит первой — «попытка команды в потоке консьюмера», он пройдёт датчик и унесёт
  отметку; если вторая команда упадёт, повтор сообщения будет пропущен. Behavior так сделать не может (вложенная
  команда), только декоратор диспетчера. Закрывается сменой `bool commandSent` на тип команды консьюмера
  (`Type? command`): коммитит только попытка этой команды и только один раз. Это ещё одно изменение публичного члена и
  правило «один успешный коммит на шаг», поэтому не делал без решения. **Рекомендую сделать** отдельным изменением.
- **Гонка задачи, запущенной внутри команды консьюмера без ожидания.** Если такая задача коммитит в те наносекунды,
  когда команда уже вышла из диспетчера, а шаг отправки ещё не дошёл до своего `finally`, её коммит унесёт отметку.
  После `finally` отметка не действует. Той же природы давняя гонка за разрешение на коммит попытки: задача,
  коммитящая в середине команды, — ошибка кода, и датчик ловит её во всех случаях, кроме этого окна.
- **Время в замере «после»** снято на загруженной машине (см. «Замер»): аллокации доказаны, время в двух ровных
  прогонах в пределе, окончательное слово — за замером оркестратора.
- **Строка 1102 про ожидание `LockAsync`** — в плане отложена на после слияния Б, в брифе её нет.

## Проверки

- `dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок.
- `scripts/test-fast.sh --all` — зелёный (16 сборок).
- Тесты своих пакетов с Docker: `Koto.Messaging.Wolverine.Postgres.Tests` 77/77, `Koto.EventSourcing.Marten.Tests`
  52/52, `Koto.Infrastructure.EFCore.Tests` 67/67, `Koto.Messaging.Wolverine.Tests` 59/59, `Koto.Application.Tests`
  218/218 (всё повторено на `f71c18a`).
- `python3 scripts/sync-snippets.py --check` — `out of date: nothing`; `python3 scripts/check-skill-names.py` —
  `329 references, all known`.
- Полный `dotnet test Koto.slnx`, нагрузку и `kill -9` не запускал (правило 3).

## Ревью

### Оркестратор, по диффу `3612485`

**Замечание 1. Поток `Starter.Consumer` никто не завершает.** Задача, начатая внутри `ToCommandAsync` и пережившая шаг,
навсегда видела «консьюмер считает команду»: любой её коммит и любая её команда бросали исключение.

Принято, исправлено в `f71c18a` предложенной формой:

```csharp
public static async Task<T> OnlyTheCommandCommits<T>(string consumer, bool commandSent, Func<Task<T>> step)
{
    var flow = RunningCommand.EnterConsumer(consumer, commandSent);
    try { return await step().ConfigureAwait(false); }
    finally { RunningCommand.Leave(flow); }   // Over = true
}
```

Лучшей формы не нашёл. `IDisposable`-область (`using (CommandTransaction.ConsumerStep(...))`) завершала бы поток так
же, но пометку ставила бы в потоке вызывающего: замечание 2 осталось бы договорённостью.

**Замечание 2. Вызов из не-async метода протекал в поток вызывающего.** Принято, закрыто той же формой: `AsyncLocal`
присваивается внутри async-метода библиотеки, вызывающий его не видит, каким бы он ни был.

**Найдено по дороге: отметку уносила задача, пережившая сообщение.** Тест на задачу, запущенную хендлером команды
консьюмера без ожидания, показал вторую половину той же ошибки. Поток такой задачи после команды свободен, но ссылка
на ожидающую отметку остаётся в её `ExecutionContext`: её собственный коммит и коммит отправленной ею команды снова
писали отметку сообщения (в тесте — три записи вместо одной) и перезаписывали `Written`. Теперь отметка перестаёт
действовать в `finally` шага отправки (`Pending.Sent`), раньше, чем завершается поток шага.

Тесты, красные до правки:

| Тест | Без правки |
|---|---|
| `CommandFlowTests.A_task_that_outlives_a_step_of_the_consumer_commits_and_sends_a_command` (оба шага) | `Koto: a unit of work committed while Billing.ChargeOnOrder.ToCommandAsync ran…` и `…was sending its command, outside the command's transaction…` |
| `CommandFlowTests.A_task_that_outlives_a_failed_step_of_the_consumer_commits` | то же исключение (мутация А) |
| `CommandFlowTests.A_step_does_not_mark_the_flow_of_its_caller` | падает с не-async реализацией (мутация Б) |
| `OneCommitPerMessageTests.A_task_started_in_ToCommandAsync_is_free_once_the_message_is_handled` | `…committed while …PrintAndStartATask.ToCommandAsync ran…` |
| `OneCommitPerMessageTests.A_task_started_while_the_command_was_sent_is_free_once_the_message_is_handled` | `…was sending its command, outside the command's transaction…` |
| `OneCommitPerMessageTests.A_task_that_outlives_the_message_does_not_carry_its_mark_into_a_commit_of_its_own` | `Expected marks.Written to be 1 …, but found 3` |

Мутации на готовом коде: А — убрать `Leave(flow)` из `finally`: падают пять тестов; Б — сделать член не-async
(`ContinueWith` вместо `await`): падают `A_step_does_not_mark_the_flow_of_its_caller` и
`A_task_that_outlives_a_failed_step…`; В — участник не смотрит на `Sent`: падает
`A_task_that_outlives_the_message_does_not_carry_its_mark…`.

Путь HTTP-команды не затронут (`Enter`/`Leave`/`BeginAttempt` те же), замер не повторял. На пути консьюмера шаг
отправки стал async-лямбдой: одна машина состояний на сообщение.

Что эта правка не закрывает — в «Не сделано»: вторая команда в потоке консьюмера через декоратор диспетчера
(рекомендую закрыть типом команды вместо `bool`) и наносекундное окно для задачи, запущенной внутри команды.
