# Раунд 5, поток consumer (Б): отметка консьюмера и состояние потока команды

Ветка `fix/rv5-consumer` от `fix/review-2026-12` (`52b1e3b`). Бриф: `fix5-briefs/consumer.md`, задание владельца:
`fix5-briefs/owner-round5.md` (находка 1, «цена команды»). Источник: `review5/reports/review5-runtime.md` (§3 находка 1,
мелочь 3, идеи 1–2), `review5/reports/review5-core.md` (§3, идея 4), проба `review5/probes/review5-runtime/new5/N5`.
Ревью: `round5/reviews/consumer.md` (Б-1…Б-5, перепроверка П-1…П-3) и замечания оркестратора, ответы — в разделе
«Ревью». В ветку влит `fix/review-2026-12` (`7da8444`: потоки А, В, Д, Ж), конфликтов не было.

| Коммит | Что |
|---|---|
| `3ca124f` | Находка 1 и мелочь 3: отметка только в транзакции попытки команды, любой другой коммит в потоке консьюмера — исключение; одно состояние потока в одном `AsyncLocal`; тесты |
| `902a7af` | Цена команды: диспетчер передаёт вызов аргументами, без замыкания на каждую отправку |
| `cc14650` | Консьюмер, вызванный внутри команды, не прячет эту команду: его команда остаётся вложенной |
| `f71c18a` | Замечания оркестратора: пометка потока живёт в шаге — `OnlyTheCommandCommits` выполняет шаг и завершает его поток |
| `a80e5c9` | Решение по второй команде и ревью Б-1…Б-4: отметка в объекте потока, её получает только коммит попытки команды консьюмера, один раз; консьюмер внутри команды видит её транзакцию; 1104 называет ключ дубликата |
| `3b8c229` | Перепроверка П-1 и П-2: шаг сообщения не идёт внутри другого шага; обработчики доменных событий коммита отметку не получают |
| `949eaab` | Слияние `fix/review-2026-12` (`7da8444`) |
| `6e5539f` | Тест: 1104 для дубликата в хранилище в памяти |

## Сделано

### 1. Отметку «обработано» получает только коммит команды консьюмера

**Причина (находка 1).** `ConsumedMessageMark` писал отметку в любую транзакцию единицы работы, которая коммитилась в
потоке, пока шёл `SendAsync`. Behavior сервиса перед `TransactionBehavior` коммитил в своём scope и уносил отметку.
Команда падала, `ReleaseAsync` ничего не удалял, повтор получал `AlreadyProcessed`.

**Как устроено теперь.** Консьюмер выполняет оба шага через один член:

```csharp
CommandTransaction.OnlyTheCommandCommits<T>(string consumer, Type? command, object? mark, Func<Task<T>> step)
```

Он помечает поток, выполняет шаг и в `finally` завершает поток. Датчик стоит в начале любого коммита:
`CommandTransaction.EnsureTheCommandCommits()`, его зовут все три единицы работы (EF Core, Marten, в памяти), сигнатура
прежняя.

| Шаг консьюмера | Что коммитит в потоке | Иначе — исключение в начале коммита |
|---|---|---|
| `ToCommandAsync` (`command: null`) | ничего | «a unit of work committed while X.ToCommandAsync ran…» |
| отправка команды (`command: typeof(TheCommand)`) | попытка этой команды, первая успешная; повтор после отката разрешён | коммит вне транзакции команды: «…committed while X was sending its command Y, outside the command's transaction…»; команда другого типа: «Z committed while X was sending its command Y… One command per message…»; та же команда после успешного коммита: «Y committed a second time while X was sending it for one message…»; коммит в середине команды — прежний текст |

**Отметка лежит в объекте потока, а не в отдельном `AsyncLocal`.** Участник коммита берёт её через
`CommandTransaction.MarkOfTheMessage`. Значение не `null` только в живом потоке, в котором датчик только что пропустил
коммит попытки команды консьюмера, и вне обработчиков доменных событий этого коммита. Хендлер команды, обработчик
доменного события, коммит чужой команды, задача, пережившая команду или шаг, получают `null`:
отметку нельзя унести ни своим коммитом единицы работы, ни своей командой. Своего `AsyncLocal` у пакета Messaging
больше нет.

Исключение бросается до сохранения и до обработчиков доменных событий: отказанный коммит не пишет ничего.

Шаг сообщения не идёт внутри другого шага: `OnlyTheCommandCommits`, вызванный в потоке шага консьюмера, бросает
«X started a step of a message while Y was sending its command Z… does not run inside another one». Иначе внутренний
шаг заменил бы правила внешнего. Консьюмер, вызванный внутри команды шага, идёт через поток команды и под запрет не
попадает.

### 2. Текст о побочном коммите внутри команды (мелочь 3)

Было: `IUnitOfWork.CommitAsync was called by WithSideCommit while the transaction of WithSideCommit is open` — называло
хендлер, хотя коммитила единица работы другого scope. Стало:

> Koto: a unit of work in this flow committed while the transaction of WithSideCommit is open (WithSideCommit was
> running). The transaction commits when the handler returns a success and rolls back on a refusal
> (TransactionBehavior); a commit in the middle, also by a unit of work of another scope, would commit a part of the
> command on its own. Return the result instead. An audit row written in a scope of its own has its place in the
> command: a domain event handler writes it in the command's transaction, and a write that must survive a refusal
> belongs to a success: return an outcome that says what happened, and let the endpoint answer it with the refusal.

### 3. Одно состояние потока в одном `AsyncLocal`

`RunningCommand` (`CQRS/NestedCommandException.cs`) хранит один объект `Flow` (48 Б): что исполняется, транзакция
попытки, счётчик исходящих вызовов, шаг сообщения консьюмера. Диспетчер кладёт объект в `AsyncLocal` один раз на
команду. `TransactionBehavior` и `DomainEventDispatcher` меняют его поля на месте. Датчики работают как раньше:
вложенная команда, коммит из хендлера, счётчик исходящих вызовов, 1102–1104.

**Поток, чей владелец закончил, закрыт** (`Flow.Over`): задача, запущенная внутри команды или шага консьюмера и
пережившая их, видит «ничего не исполняется» и заводит свой объект, а не меняет чужой.

Шов с потоком Г сохранён: `RunningCommand.TransactionIsOpen`, internal, тот же смысл. Консьюмер, вызванный внутри
команды (`IMessageBus.InvokeAsync` из хендлера), видит её открытую транзакцию: шов отвечает `true`, `CountOutgoingCall`
считает вызов в попытку внешней команды (он попадает в 1102). Коммитить в этом потоке нельзя.

### 4. Диспетчер без замыкания

`RunCommand` и `Observe` получали вызов как `Func<Task<TResponse>>`: замыкание и делегат, 112 Б на каждую отправку.
Теперь инвокер и запрос идут аргументами (`Invoker<TRequest, TResponse>`), поведение то же.

### 5. Warning 1104 называет ключ дубликата (заметка оркестратора)

После `f4760fc` (поток Д) нарушение уникального ключа видно в журнале EF Core только на Debug. 1104 для дубликата теперь
добавляет первую строку сообщения базы — той из исключений цепочки, у которой SQLSTATE `23505`:

> OpenAccount lost the race 2 times (the same key written by another command: 23505: duplicate key value violates
> unique constraint "PK_Accounts") and gave up: it answers general.aggregate.already-exists

Значения строки в журнал не попадают: у Npgsql они в `DETAIL`, на отдельной строке. Проверено на настоящем PostgreSQL
со строкой подключения `Include Error Detail=true`: в 1104 есть имя ограничения, нет `DETAIL` и нет значения ключа.
В хранилище в памяти (`Koto.Testing`, `DuplicateKey` потока Д) текст такой: «OpenWallet lost the race 2 times (the
same key written by another command: Wallet WalletId { Value = 5f… } is already stored: an aggregate is added once.)
and gave up: it answers general.aggregate.already-exists». Идентификатор агрегата виден, но это тестовое хранилище.
Закреплено тестом `Koto.Testing.Tests/InMemoryDuplicateKeyWarningTests`.

## Замер: цена команды

BenchmarkDotNet ShortRun, `Program.cs` из `bench-before`, пакеты ветки в своём фиде, кэш NuGet изолирован
(`round5/consumer/bench-after`, логи `round5/consumer/logs/`). «До» — `round5/logs/bench-before-run{1,2}.log` (`52b1e3b`).

| Метод | Ревью 4 | До (`52b1e3b`) | После п. 3 (`3ca124f`) | `cc14650` | `a80e5c9` |
|---|---|---|---|---|---|
| `Dispatcher_Log_Validate_Tx_*`, аллокации | 2 816 Б | 2 936 Б | 2 864 Б | 2 752 Б | **2 752 Б** |
| `Dispatcher_NoBehaviors`, аллокации | 1 096 Б | 1 096 Б | 1 144 Б | 1 032 Б | **1 032 Б** |
| `Dispatcher_Log_Validate_Tx_*`, время | 540–576 нс | 538–591 нс | 521–531 нс | 540–569 и 549–553 нс; зашумлённые прогоны 602–691 нс | 580–587 нс (прогон 1), 527–557 нс (прогон 2) |
| `Dispatcher_NoBehaviors`, время | — | 177–178 нс | 183 нс | 174–193 нс | 175–192 нс |
| `DirectHandler` (база прогона) | — | 34–35 нс / 320 Б | 36 нс / 320 Б | 35–37 нс / 320 Б | 34–38 нс / 320 Б |

- **Аллокации детерминированы, цель достигнута:** 2 752 Б против предела 2 816 Б, на 184 Б меньше, чем «до». Ушли
  второе присваивание `AsyncLocal` (`ExecutionContext` 40 Б и карта на два значения 48 Б) и объект `Attempt` 32 Б,
  пришёл `Flow` 48 Б (−72 Б); ушли замыкание 48 Б и делегат 64 Б (−112 Б). Правки по ревью размер `Flow` не изменили:
  состояние сообщения живёт в отдельном объекте, который создаётся только на пути консьюмера. После `a80e5c9` замер
  не повторял: `3b8c229` заменил два флага одним байтом состояния коммита, объект остался 48 Б, путь HTTP-команды тот же.
- **Время:** все прогоны «после» шли при средней нагрузке машины 17–85 (параллельные потоки раунда гоняли тесты).
  Ровные прогоны дают 527–587 нс при пределе 576 нс и «до» 538–591 нс: в пределах разброса, не хуже «до». Доверительный
  интервал итоговых прогонов ±270–960 нс, так что вторая значащая цифра — шум. Время стоит подтвердить замером
  оркестратора на разгруженной машине: пакеты итогового коммита лежат в `round5/consumer/feed`, команда
  `cd round5/consumer/bench-after && dotnet run -c Release -- --filter '*PipelineBench*'`; мои логи —
  `bench-after-run{1..4}.log`, `bench-final-run{1,2}.log`.

## Критерии приёмки

| Критерий | Доказательство |
|---|---|
| 1. Тест по пробе N5 на EF и Marten, красный без исправления | `Koto.Messaging.Wolverine.Postgres.Tests/OneRoad/SideCommitInTheConsumersFlowTests.A_behavior_that_commits_before_the_commands_transaction_throws_and_the_retry_does_the_work` и одноимённый в `Koto.EventSourcing.Marten.Tests/SideCommitInTheConsumersFlowTests`. До исправления (EF): `Runs to be 2, but found 1`, работы 0, текста нет; Marten: `Runs … found 1`, `Balance to be 6, but found 10` |
| 2. Любой коммит в потоке консьюмера вне попытки его команды — исключение с понятным текстом | Те же тесты; `OneCommitPerMessageTests` (13 тестов, без базы) и `CommandFlowTests` (25 тестов). Вторая команда через обёртку диспетчера, до и после команды консьюмера: `A_second_command_sent_before_the_consumers_command_throws_and_the_retry_does_the_work` и `…_after_…` на EF и на Marten. На `3612485` красные: EF «до» — `Runs … found 1`, работы 0; Marten «до» — `Runs … found 1`, `Balance … found 10`; «после» — исключения нет. Та же команда после успешного коммита: `…the_command_sent_again_after_it_committed_does_not_commit` (Application и Wolverine); после сбоя — разрешена: `…sent_again_after_it_failed_commits…` |
| 3. Отметка едет с попыткой, которая закоммитила; прежние гарантии зелёные | EF: `SideCommit….A_command_that_loses_a_race_at_commit_is_repeated_and_its_mark_commits_with_the_attempt_that_wins`; Marten: `SideCommit….A_payout_that_loses_a_race_at_commit_is_repeated_and_its_mark_commits_with_the_attempt_that_wins` (новый: триггер даёт `40001` на COMMIT после записи отметки). Оба считают декоратором хранилища: в транзакции отметка писалась дважды, после коммита — ни разу. Красные при мутациях ревьюера m6 и m7 |
| 4. Один `AsyncLocal`, замер, не дороже ревью 4 | Таблица выше: 2 752 Б ≤ 2 816 Б; время в пределах разброса, см. оговорку. Второго `AsyncLocal` у отметки больше нет |
| 5. Шов `RunningCommand.TransactionIsOpen` сохранён | Имя, тип и смысл прежние, в том числе для консьюмера внутри команды: `A_consumer_invoked_inside_a_command_still_sees_the_commands_transaction` (Application и Wolverine), `TransactionDurationTests.A_call_of_a_consumer_invoked_inside_the_command_counts_into_the_commands_attempt` (1102 говорит «…inside it: 3») |
| 6. Текст о побочном коммите называет единицу работы потока | `CommandFlowTests.A_commit_of_another_scope_inside_the_command_says_a_unit_of_work_of_the_flow_committed`; обновлены проверки текста в `CommitInTheHandlerTests` (EF), `SaveInsideTheCommandTests` (Marten), `InMemoryFailedCommitTests` (в памяти) |

### Мутации итогового кода

| Мутация | Красные тесты |
|---|---|
| нет проверки «команда консьюмера» (`command != step.Command`) | Application 2, Wolverine 2, EF 2, Marten 2 (вторая команда до и после) |
| нет проверки «один успешный коммит» (`step.Committed`) | `…sent_again_after_it_committed…` (Application, Wolverine) |
| отметка видна вне коммита (без `Committing`) | `The_mark_of_the_message_is_handed_to_the_commit_of_the_consumers_command_only` |
| отметка видна закрытому потоку | Application 3, Wolverine 3, в том числе `A_task_that_outlives_the_consumers_command_gets_no_mark_for_its_commits` и `A_task_that_outlives_the_message_does_not_carry_its_mark_into_a_commit_of_its_own` |
| шаг не завершает поток (`Leave` убран из `finally`) | Application 3, Wolverine 2 (задача, пережившая шаг) |
| консьюмер внутри команды не видит её транзакцию | Application 2 (в том числе тест 1102), Wolverine 1 |
| m11 ревьюера: нет `EndAttempt` | `A_behavior_before_the_transaction_commits_after_the_command_outside_a_consumer` |
| m6 ревьюера: отметка только в первой попытке | тест гонки на EF и на Marten |
| m7 ревьюера: отметка никогда не в транзакции | тест гонки на EF и на Marten, «вторая команда после» на обоих, оба варианта «задача пережила команду» |
| 1104 без имени ключа | `TransactionConflictTests.A_duplicate_that_gave_up_names_the_key…`, `DuplicateKeyWarningTests` (PostgreSQL) |

Правки перепроверки (`3b8c229`) красные до правки: `A_step_inside_the_computing_step_is_refused…` и
`A_step_inside_the_sending_step_is_refused…` — `Expected a <System.InvalidOperationException> to be thrown, but no
exception was thrown`; `A_domain_event_handler_of_the_commit_gets_no_mark_and_the_participant_after_it_does` —
`Expected journal.MarkSeenByADomainEventHandler to be <null>…, but found System.Object`.

Ранее проверено: без правила «закрытый поток никто не меняет» падает
`CommandFlowTests.Two_flows_that_outlive_one_command_do_not_see_each_other`; без переноса `Running` в поток консьюмера —
`OneCommitPerMessageTests.A_consumer_invoked_inside_a_command_does_not_send_its_command`.

## Решил сам

- **Датчик в `EnsureTheCommandCommits()`, а не в участнике коммита.** Исключение раньше любой записи, одно место для
  трёх единиц работы и для своей единицы работы сервиса, одинаково в памяти и на базе.
- **Два публичных члена в `CommandTransaction`, а не `InternalsVisibleTo`.** Обоснование каждого — в «Ломающих
  изменениях», п. 6. Класс тот же, через который пакеты уже говорят с состоянием потока.
- **Отметка — непрозрачный `object` в объекте потока.** Так её видит только тот коммит, который пропустил датчик.
  Альтернатива без геттера: шаг принимает `ICommitParticipant`, а `Koto.Application` регистрирует своего участника,
  который его вызывает. Публичных членов на один меньше, но нужны правки в двух чужих файлах
  (`Koto.Application/ServiceCollectionExtensions.cs`, `Koto.Messaging.Wolverine/ServiceCollectionExtensions.cs` потока Г).
  Не делал; если оркестратор предпочтёт эту форму при слиянии, переделка — около тридцати строк.
- **Исключение для второй команды — на коммите, а не на отправке.** Правило владельца говорит о коммитах; команда,
  которая ничего не фиксирует, отметку унести не может. Запрет на отправке отказал бы и повтору команды обёрткой после
  сбоя, а он законен.
- **Вторая команда после команды консьюмера.** Работа команды консьюмера и отметка уже зафиксированы вместе, вторая
  команда откатывается, сообщение падает с исключением, повтор Wolverine пропускается как обработанное. «Отметки нет»
  здесь невозможно и не нужно: работа сообщения сохранена ровно один раз. С хранилищем отметок без транзакции (в
  памяти) повтор выполнит команду консьюмера ещё раз — это его обычное «хотя бы один раз».
- **Вне потока консьюмера правило не менял.** Behavior перед `TransactionBehavior`, который коммитит в своём scope в
  HTTP-запросе, по-прежнему разрешён, до команды и после неё (тесты `The_consumers_flow_ends_with_its_step`,
  `A_behavior_before_the_transaction_commits_after_the_command_outside_a_consumer`).
- **Своя единица работы без `EnsureTheCommandCommits()` отметку в транзакцию не получает.** Раньше получала. Теперь
  консьюмер пишет её после коммита, как с хранилищем в памяти: «хотя бы один раз» вместо молчаливой потери.
- **Замыкание в диспетчере убрал**, чтобы уложиться в предел по аллокациям.
- **Тест гонки на Marten (`MartenWithWolverineTests`) исправлен.** «Соперник» коммитил внутри потока команды; тест
  проходил через повтор Wolverine, а не через повтор команды. Соперник перенесён в свой поток, тест считает доставки.
- **1104: первая строка сообщения того исключения, у которого SQLSTATE `23505`**, а не `GetBaseException()`: это то же
  исключение во всех известных цепочках, но поиск по SQLSTATE не зависит от того, что лежит глубже.
- **Фикстура `tests/Fixtures/Parcels/Audited.cs`** — новый файл в общей сборке фикстур; существующие файлы не тронуты.

## Ломающие изменения

**1. In the flow of a consumer's message only one commit happens: the first successful attempt of the consumer's
command.** Any other commit of a unit of work throws `InvalidOperationException` before it writes anything.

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

**2. One command per message.** A wrapper of `ICqrsDispatcher` that sends a second command while a consumer's command
is sent gets an exception at the commit of that second command.

```csharp
// Before: both commands committed; the first commit carried the mark.
public async Task<AppResult> SendAsync(ICommand command, CancellationToken ct)
{
    await inner.SendAsync(new WriteAuditCommand(command), ct);   // throws at its commit in a consumer's flow now
    return await inner.SendAsync(command, ct);
}

// After: the audit is part of the command (a domain event handler), or the next message:
// the command's domain event handler publishes an integration event, and its consumer sends the next command.
```

Sending the consumer's command again after it failed stays allowed; sending it again after it committed throws.

**3. A command sent from `ToCommandAsync` throws with the in-memory unit of work of `Koto.Testing` as well** (before
only EF Core and Marten refused it), and the exception comes at the start of the commit.

**4. Exception texts.** Tests that match them need the new wording.

```text
Before: Koto: IUnitOfWork.CommitAsync was called by OpenTwoTickets while the transaction of OpenTwoTickets is open. …
After:  Koto: a unit of work in this flow committed while the transaction of OpenTwoTickets is open (OpenTwoTickets was running). …

Before: Koto: a command committed while Parcels.SplitAParcel.ToCommandAsync ran. …
After:  Koto: a unit of work committed while Parcels.SplitAParcel.ToCommandAsync ran. …
```

**5. A task that outlives its command or its message no longer belongs to it.** After the command returns, a task it
started without awaiting gets `null` from `CommandTransaction.CountOutgoingCall()` and may send a command (before:
`NestedCommandException` forever). Its commits never carry a consumer's mark.

**6. A step of a consumer's message does not run inside another one.** `CommandTransaction.OnlyTheCommandCommits`
called in the flow of a consumer's step throws `InvalidOperationException` (a consumer handled inline from
`ToCommandAsync`, a dispatcher wrapper that opens a step of its own). A consumer invoked inside a command is not
affected.

**6a. Two new public members of `CommandTransaction`**, for a package that consumes messages:

```csharp
public static Task<T> OnlyTheCommandCommits<T>(string consumer, Type? command, object? mark, Func<Task<T>> step)
public static object? MarkOfTheMessage { get; }
```

- `OnlyTheCommandCommits` runs a step of a consumer's message. `command: null` while the consumer computes its
  command: nothing commits. The type of the command while it is sent: an attempt of that command commits, once. The
  rule ends with the step. Why public: the consumer base class lives in `Koto.Messaging.Wolverine`, the state of the
  flow in `Koto.Application`.
- `MarkOfTheMessage` gives the `mark` back to an `ICommitParticipant`, and only while a unit of work commits an
  attempt of the consumer's command in that flow, outside the domain event handlers of that commit; everywhere else
  it is `null`. Why public: the participant that
  writes the mark is registered by `Koto.Messaging.Wolverine`, and the mark must come from the flow, so that no other
  commit can see it.

`IntegrationEventConsumerBase` uses both; a service needs them only for a consumer base class of its own.

**7. A hand-written unit of work that does not call `CommandTransaction.EnsureTheCommandCommits()` gets no mark in its
transaction.** The consumer writes the mark after the commit instead (at least once, as with the in-memory store).

**8. Warning 1104 for a unique violation** carries the first line of the database's message:
`(the same key written by another command: 23505: duplicate key value violates unique constraint "IX_Users_Email")`.

## Тексты для README, скилла, руководства миграции

**`src/Koto.Messaging.Wolverine/README.md`, section on consumers (after the paragraph about the mark):**

> One command and one commit per message. While a consumer handles an event, the only commit in its flow is the first
> successful attempt of the command `ToCommandAsync` returned: that commit carries the mark "consumed", so the work and
> the mark are saved together or not at all. Every other commit of a unit of work throws `InvalidOperationException`
> before it writes anything: a command sent from `ToCommandAsync` instead of returned, a pipeline behavior registered
> before `AddTransactionBehavior()` that commits in a scope of its own (an audit row), a second command sent by a
> wrapper of `ICqrsDispatcher`, the same command sent again after it committed. A consumer handled inline from
> `ToCommandAsync` throws as well: a step of a message does not run inside another one. Put such a write into the command: a
> domain event handler writes it in the command's transaction; what must survive a refusal is the command's outcome;
> a command that must follow is the next message (an integration event of the command, whose consumer sends it). A
> task the command started without awaiting it is not part of the message: its later commits carry no mark.

**`src/Koto.Application/README.md`, next to `CommandTransaction` / the recipe of a hand-written unit of work:**

> A unit of work calls `CommandTransaction.EnsureTheCommandCommits()` first thing in `CommitAsync`. It throws when the
> commit is not the one `TransactionBehavior` makes for the command whose transaction is open in this flow (a commit
> from the handler, from a domain event handler, from a unit of work of another scope). In the flow of a consumer's
> message it lets one commit through: the first successful attempt of the consumer's command. A consumer of messages
> runs its two steps through `CommandTransaction.OnlyTheCommandCommits(consumer, command, mark, step)`: computing the
> command (`command: null`, nothing commits) and sending it (the type of the command). A commit participant reads
> `CommandTransaction.MarkOfTheMessage` to get the `mark` for exactly that commit (a domain event handler of the
> commit gets `null`). A step does not run inside another step. `IntegrationEventConsumerBase` does all of it for you.

**`src/Koto.Application/README.md`, the paragraph on conflicts and Warning 1104:**

> When a command gives up on a unique violation, Warning 1104 names the key in the database's words, e.g.
> `23505: duplicate key value violates unique constraint "IX_Users_Email"`. Only the first line of the message is
> logged: the values of the row (PostgreSQL's `DETAIL`) stay out of the log.

**Skill (`skills/koto`), consumers / sagas reference, one line in the rules of a consumer:**

> A consumer's message is one command and one commit. Never commit a second unit of work or send a second command in
> the consumer's flow (a behavior before `AddTransactionBehavior()`, a scope of your own, a dispatcher wrapper): it
> throws. Audit rows go into a domain event handler; a record that must survive a refusal is the command's outcome; a
> command that must follow is the next message.

**`docs/migrations/0.5.0-preview.9-to-0.5.0-preview.10.md`:** the section "Ломающие изменения" above, items 1–8 (with 6a), as is.

**ADR-042 / ADR-037, revision note (Russian, for the ADR):**

> Ревизия 2026-12-12 (раунд 5): на сообщение консьюмера — одна команда и один коммит. Отметку «обработано» получает
> только коммит попытки команды консьюмера, первый успешный. Любой другой коммит единицы работы в потоке консьюмера —
> исключение в начале коммита (`EnsureTheCommandCommits`): пока считается команда (`ToCommandAsync`), не коммитит
> никто; пока она отправляется — только её попытка, а коммит вне транзакции, команда другого типа и та же команда
> после успеха бросают. Консьюмер выполняет оба шага через `CommandTransaction.OnlyTheCommandCommits(consumer, command,
> mark, step)`; отметка лежит в состоянии потока, участник коммита берёт её через `CommandTransaction.MarkOfTheMessage`.
> Задача, пережившая команду или сообщение, к потоку не относится и отметку не видит; обработчик доменного события
> коммита её тоже не получает. Шаг сообщения внутри другого шага — исключение.

**`PackageReleaseNotes` / `PLAN.md`, one line:**

> Consumer: one command and one commit per message; the mark "consumed" goes only to the commit of an attempt of the
> consumer's command, any other commit in the consumer's flow throws. The state of a command's flow is one object in
> one `AsyncLocal` (2 936 B → 2 752 B per transactional command). Warning 1104 names the key of a unique violation.

## Чужие файлы

- `tests/Koto.Testing.Tests/InMemoryFailedCommitTests.cs:88` — **поправил одну строку**: проверка текста исключения
  (`*IUnitOfWork.CommitAsync was called by WriteTwoNotes*` → `*a unit of work in this flow committed while the
  transaction of WriteTwoNotes is open*`). Файл не закреплён ни за одним потоком, без правки быстрый прогон красный.
- `tests/Fixtures/Parcels/Audited.cs` — новый файл в общей фикстуре (см. «Решил сам»).
- `tests/Koto.Testing.Tests/InMemoryDuplicateKeyWarningTests.cs` — новый файл в чужом тестовом проекте: 1104 для
  хранилища в памяти проверяется только там, где есть ссылка на `Koto.Testing`. Файл потока Д
  (`InMemoryDuplicateKeyTests.cs`) не тронут.
- `src/Koto.Application/IUnitOfWork.cs`, XML-док `ICommitParticipant` (не мой файл, не правил). Предлагаю добавить в
  конец `<summary>`: `A participant of a consumer of messages asks CommandTransaction.MarkOfTheMessage what to write: it
  is non-null only in the commit of an attempt of the consumer's command.`
- Потоку Г: шов на месте. `TransactionIsOpen == false` в `ToCommandAsync` обычного консьюмера и в behavior перед
  транзакцией (как раньше); `true` в консьюмере, вызванном внутри команды (как раньше, ревью Б-2); `false` в задаче,
  пережившей команду (раньше оставалось `true` навсегда).

## Не сделано и почему

- **Запись мимо единицы работы** в потоке консьюмера (`DbContext.SaveChangesAsync()` или `session.SaveChangesAsync()` в
  своём scope из behavior) этот датчик не видит: участников такой коммит не зовёт и отметку не несёт, работа не
  теряется, но строка аудита переживает откат и повторяется при повторе сообщения. Это датчик записи потока Г.
- **Гонка за разрешение на коммит попытки.** Задача, запущенная внутри команды без ожидания и коммитящая в те
  наносекунды, когда `TransactionBehavior` уже разрешил коммит попытки, а единица работы ещё не дошла до датчика,
  забирает разрешение, а в потоке консьюмера и отметку; коммит самой попытки тогда бросает исключение. Так было и на
  базе (ревьюер: не регрессия). Задача, коммитящая в середине команды, — ошибка кода, и датчик ловит её во всех случаях,
  кроме этого окна. Закрыть можно привязкой разрешения к потоку исполнения, ценой 8 Б на команду; не делал без решения.
  Окно «между выходом команды из диспетчера и `finally` шага» из прошлой версии отчёта закрыто по построению (Б-1).
- **Время в замере «после»** снято на загруженной машине (см. «Замер»): аллокации доказаны, время в пределах разброса,
  окончательное слово — за замером оркестратора.
- **Строка 1102 про ожидание `LockAsync`** — в плане отложена на после слияния Б, в брифе её нет.

## Проверки

На итоговом дереве (после слияния `7da8444` и теста 1104 в памяти):

- `dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок.
- `scripts/test-fast.sh --all` — зелёный (17 сборок, вместе с `Bonus.Tests` 133/133).
- Тесты своих пакетов с Docker: `Koto.Messaging.Wolverine.Postgres.Tests` 81/81, `Koto.EventSourcing.Marten.Tests`
  55/55, `Koto.Infrastructure.EFCore.Tests` 69/69, `Koto.Messaging.Wolverine.Tests` 64/64 (с Kafka),
  `Koto.Application.Tests` 235/235, `Koto.Testing.Tests` 169/169 (1 пропущен).
- `samples/Bonus/Bonus.Tests` вместе с Integration — 138/138: консьюмеры саги из примера живут под новыми правилами
  без правок.
- `python3 scripts/sync-snippets.py --check` — `out of date: nothing`; `python3 scripts/check-skill-names.py` —
  `329 references, all known`.
- Полный `dotnet test Koto.slnx`, нагрузку и `kill -9` не запускал (правило 3).
- Временный worktree для красного прогона на `3612485` удалён; контейнеров и процессов за собой не оставил.

## Ревью

### Оркестратор, по диффу `3612485`

**Замечание 1. Поток `Starter.Consumer` никто не завершает.** Принято. `OnlyTheCommandCommits` выполняет шаг и в
`finally` завершает поток (`f71c18a`). Тесты: `CommandFlowTests.A_task_that_outlives_a_step_of_the_consumer_commits_and_sends_a_command`
(оба шага), `…a_failed_step…`, `OneCommitPerMessageTests.A_task_started_in_ToCommandAsync_is_free_once_the_message_is_handled`,
`…started_while_the_command_was_sent…`. Красные без `Leave` в `finally`.

**Замечание 2. Вызов из не-async метода протекал в поток вызывающего.** Принято, закрыто той же формой: `AsyncLocal`
присваивается внутри async-метода библиотеки. Тест `CommandFlowTests.A_step_does_not_mark_the_flow_of_its_caller`,
красный с не-async реализацией. Формы лучше не нашёл: `IDisposable`-область завершала бы поток так же, но пометку
ставила бы в потоке вызывающего.

### Оркестратор: вторая команда в потоке консьюмера

Сделано (`a80e5c9`): `bool commandSent` заменён типом команды консьюмера, коммитит только попытка этой команды, и
успешный коммит в шаге один. Тесты и красные прогоны — критерий 2 и таблица мутаций. Про случай «после» см. «Решил
сам»: отметка стоит вместе с работой команды консьюмера, вторая команда не сохранена, сообщение падает с исключением.

### Ревьюер, `round5/reviews/consumer.md`

**Б-1 (блокер). Задача, пережившая команду консьюмера, уносит его отметку.** Принято, исправлено по построению.
Отметка лежит в объекте потока (`ConsumerStep.Mark`), `ConsumedMessageMark.Current` удалён. Участник получает её через
`CommandTransaction.MarkOfTheMessage` только в живом потоке, в котором датчик пропустил коммит попытки команды
консьюмера. Задача, пережившая команду или шаг, держит закрытый поток: её коммит единицы работы и её команда отметку
не видят. Мой промежуточный вариант (`Pending.Sent` в `finally`) убран.

Проба ревьюера вошла в тесты: `SideCommitInTheConsumersFlowTests.A_task_that_outlives_the_consumers_command_does_not_carry_the_mark_away`
(EF + PostgreSQL), два варианта — фоновая задача шлёт свою команду и коммитит свою единицу работы. Итог: runs 3,
работа 1, отметка 1, запись задачи сохранена, отметку в транзакцию писал один коммит, текста «its claim is not there»
в журнале нет. На `3612485` оба варианта красные: `late.Runs to be 3 …, but found 2`, работы 0. Без базы:
`CommandFlowTests.A_task_that_outlives_the_consumers_command_gets_no_mark_for_its_commits` (окно между концом команды и
концом шага) и `OneCommitPerMessageTests.A_task_that_outlives_the_message_does_not_carry_its_mark_into_a_commit_of_its_own`.

**Б-2 (важно). Консьюмер внутри команды прячет её транзакцию.** Принято. Поток консьюмера помнит поток, внутри которого
его вызвали: `TransactionIsOpen` и `CountOutgoingCall` смотрят в него, вызов считается в попытку внешней команды и
попадает в 1102. Коммитить нельзя: команда консьюмера — вложенная, коммит единицы работы бросает исключение. Проба
ревьюера вошла как `A_consumer_invoked_inside_a_command_still_sees_the_commands_transaction` (Application и Wolverine),
плюс `TransactionDurationTests.A_call_of_a_consumer_invoked_inside_the_command_counts_into_the_commands_attempt`.

**Б-3 (мелочь). `EndAttempt` не закреплён тестом.** Принято. Проба вошла как
`CommandFlowTests.A_behavior_before_the_transaction_commits_after_the_command_outside_a_consumer`; при m11 красная.

**Б-4 (мелочь). «Отметка в транзакции команды» не закреплена.** Принято. Хранилище в тестах гонки обёрнуто счётчиком:
в транзакции отметка писалась дважды (проигравшая попытка и победившая), `CompleteAsync` после коммита не вызывался. На
Marten добавлен отдельный тест, в котором первая попытка пишет отметку и проигрывает на COMMIT: в прежнем тесте
конфликт версии наступал до участника. Оба теста красные при m6 и m7.

**Б-5 (мелочь). Изменения сверх брифа.** Без действий, как решил оркестратор. Замечание «вместе с правилом `Flow.Over`
нужно снимать и отметку» выполнено правкой Б-1.

**Подозрения ревьюера.** Ленивые фоновые циклы — частный случай Б-1, закрыт. Общее разрешение `CommitAllowed` для
детей потока — в «Не сделано».

### Заметка оркестратора: 1104 и имя ключа

Сделано, п. 5 «Сделано». Тесты: `TransactionConflictTests.A_duplicate_that_gave_up_names_the_key_the_database_named_without_the_values_of_the_row`
и `DuplicateKeyWarningTests.A_duplicate_that_gave_up_names_the_constraint_and_not_the_values_of_the_row` (PostgreSQL,
`Include Error Detail=true`).

### Перепроверка ревьюера (голова `61b1935`): «принять», мелочи П-1…П-3

**П-1. Шаг внутри шага обходит «одна команда на сообщение» и «ничего не коммитит в `ToCommandAsync`».** Принято,
`3b8c229`. `EnterConsumer` бросает исключение, если живой поток сам шаг консьюмера; текст называет оба консьюмера и
говорит, что делать. Консьюмер, вызванный внутри команды шага, идёт через поток команды и под запрет не попадает. Пробы
ревьюера вошли как `CommandFlowTests.A_step_inside_the_computing_step_is_refused_and_its_command_does_not_run` и
`…the_sending_step…`; обратный случай — `A_consumer_invoked_inside_the_command_of_a_step_is_not_a_step_inside_a_step`.

**П-2. В окне коммита отметку видел код обработчиков доменных событий.** Принято, `3b8c229`. Состояние коммита попытки
стало одним байтом (`None` → `Allowed` → `Running` ↔ `Handling`): пока исполняется обработчик доменного события,
`MarkOfTheMessage` отвечает `null`; участникам после обработчиков отметка выдаётся. XML-док обоих членов поправлен.
Тест `CommandFlowTests.A_domain_event_handler_of_the_commit_gets_no_mark_and_the_participant_after_it_does`.

**П-3. Публичная поверхность.** Без действий: оркестратор принял два члена.

### Оркестратор: слияние и 1104 в памяти

`fix/review-2026-12` (`7da8444`) влит без конфликтов (`949eaab`). `Bonus.Tests` с Integration зелёные, консьюмеры саги
правок не потребовали. Отложенный тест на 1104 в хранилище в памяти дописан:
`Koto.Testing.Tests/InMemoryDuplicateKeyWarningTests.A_duplicate_that_gave_up_says_which_aggregate_was_stored_already`.


### Оркестратор, после слияния: текст строк 2014 и 2015

Обе строки обещали «the event will be retried or moved to the dead letter queue», хотя что будет дальше, решает политика
повторов (у сервиса может быть своё правило по типу исключения, в том числе `Discard()`). Теперь обе кончаются так:
«…attempt {Attempt}; the retry policy decides what follows: by default the event is retried, then moved to the dead
letter queue». Так же поправлены XML-док класса и комментарий у `throw` в `IntegrationEventConsumerBase`. Тест
`IntegrationEventConsumerBaseTests.A_failed_attempt_says_the_retry_policy_decides_what_follows_and_names_the_default`
(обе строки), красный до правки. README, скилл и руководство миграции текст строк не цитируют, правок не нужно.
Строку 2013 («has not answered yet… the event will be retried») не трогал: в задании её нет; она обещает повтор так же
безусловно.
