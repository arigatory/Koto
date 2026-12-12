# Раунд 4, поток misc (C9, C10, C11, C12)

Ветка `fix/rv4-misc` от `fix/review-2026-12` (`22a0821`). Бриф: `fix4-briefs/misc.md`, решения C9–C12 —
`fix4-briefs/owner-decisions-4.md`.

| Решение | Что сделано | Тест |
|---|---|---|
| C9 | Marten: `session.SaveChangesAsync()` во время команды бросает исключение, вне команды работает как раньше. EF не тронут | `SaveInsideTheCommandTests` (Postgres): 4 теста |
| C10 | `general.server.failed` со статусом в `details.status` для 5xx без тела, кроме 500 и 503; `general.response.empty` и `general.remote.unknown-error` дают 502 по точному коду; `general.request.refused` не тронут | `LibraryStatusSensorTests` (датчик без исключений), `StatusClassTests` (новый датчик по `Koto.Infrastructure.Http`), `ErrorHttpStatusTests` |
| C11 | Консьюмер не пишет исключение, которое уже записал `LoggingBehavior`: на сбой коммита одна строка `Error` от Koto | `NotYetLogTests.A_failed_commit_of_the_consumers_command_is_one_error_of_koto_per_attempt` (Postgres, настоящий сбой коммита триггером), `IntegrationEventConsumerBaseTests`, `PipelineBehaviorTests` |
| C12 | Текст рецепта ниже, в «Что поменять в скилле» и «Тексты для чужих файлов» | — |

## C9. Marten: сохранение сессии во время команды

Сохранение сессии на Marten и есть коммит транзакции команды. Поэтому хендлер, который вызывал
`session.SaveChangesAsync()`, фиксировал полкоманды: сырой SQL, документы и то, что было до вызова. Если команда потом
отказывала, всё это уже было записано.

Теперь у `MartenAggregateTracker` один слушатель сессии (`SaveGuard`, он уже был для застейдженных агрегатов) и два
состояния:
- команда идёт: от `MartenUnitOfWork.BeginTransactionAsync` до конца транзакции (коммит, откат, сбой коммита);
- сохраняет сама единица работы: и коммит, и откат через отказ участника.

Пока идёт команда, сохранение сессии мимо единицы работы бросает исключение:

> Koto: IDocumentSession.SaveChangesAsync was called while a command runs. The session's save is the commit of the
> command's transaction, so it would commit half the command. Leave the commit to the unit of work: the command pipeline
> commits the session's documents, events and SQL when the handler returns.

Исключение выходит из хендлера, `TransactionBehavior` откатывает всё. Чтобы слушатель сработал и тогда, когда у
сессии нет своей работы (Marten пропускает такое сохранение вместе со слушателями), `BeginTransactionAsync` ставит в
очередь `SELECT 1`, как уже делал `Append`. Флаг `_written` (единица работы записала потоки) заменён флагом «сохраняет
единица работы»: он точнее и покрывает откат.

Вне команды (без `BeginTransactionAsync`, после конца команды в том же scope) сессия сохраняется как раньше. Прежний
отказ «застейдженные агрегаты потеряют события» остался.

Тесты (`tests/Koto.EventSourcing.Marten.Tests/SaveInsideTheCommandTests.cs`, Postgres):
- `Saving_the_session_while_a_command_runs_throws_and_commits_nothing` (команда отказывает или соглашается): исключение,
  ни строки сырого SQL, ни документа;
- `After_a_refused_save_the_next_command_of_the_scope_commits_only_its_own_work`;
- `Outside_a_command_the_session_saves_as_usual`: до команды, сама команда и после неё в одном scope.

Весь `Koto.EventSourcing.Marten.Tests` зелёный (45), в том числе `MartenWithWolverineTests`.

## C10. Коды `general.*`, которые выпускает библиотека

- `ServerFailed(int Status)`, код `general.server.failed`, `Koto.Api.AspNetCore`. Его получает 5xx без тела, кроме 500
  и 503: 501, 502, 504 и так далее, когда статус выставил сам эндпоинт. Раньше такой ответ уходил как
  `general.server.internal-error` со статусом эндпоинта, а классификатор давал коду 500. Статус лежит в
  `details.status`, как у `RequestRefused`. `KotoStatusCodeResponse.ErrorFor`: 500 → `ServerError`, больше 500 →
  `ServerFailed`.
- `ErrorHttpStatus`, точные коды: `general.server.failed` 500, `general.response.empty` 502,
  `general.remote.unknown-error` 502. Совпадение только по всему коду: `shop.response.empty` остаётся 422 (тест).
- `ServiceHttpClient.CodesReadByStatus` дополнен `general.server.failed`: это ответ без эндпоинта, его читают по
  статусу (тест сверяет список с ошибками пакета рефлексией).
- `general.request.refused` не тронут (переменный статус, класс 400).

Датчики:
- `LibraryStatusSensorTests.Every_code_the_library_sends_by_itself_leaves_with_the_status_of_its_code` больше никого
  не пропускает. Для кодов со статусом в `details` (`general.request.refused`, `general.server.failed`) он сверяет
  `details.status` со статусом ответа, а класс кода с классом ответа (4xx/5xx). Для остальных сверяет статус точно.
  Добавлена проверка, что 501 действительно уходит как `general.server.failed`.
- `StatusClassTests.No_code_the_client_makes_up_says_the_callers_request_was_wrong` — новый датчик для
  `Koto.Infrastructure.Http`. Он рефлексией собирает все ошибки пакета и `RemoteError.UnknownRemoteCode` и проверяет, что
  ни одна не получает 400 или 422: сбой удалённого сервиса не говорит о запросе клиента. До правки падал на
  `general.response.empty`.

## C11. Одна строка `Error` на сбой коммита консьюмера

Консьюмеру не известен конвейер: его конструктор задан у каждого наследника (`dispatcher, store, logger`), контейнера
у него нет. Поэтому проверка идёт по самому исключению, а не по настройкам:
- `LoggingBehavior<,>` запоминает исключение, которое записал на `Error` (`ConditionalWeakTable`, без изменения самого
  исключения);
- `LoggingBehavior.HasLogged(exception)` — новый публичный статический метод в `Koto.Application`;
- `IntegrationEventConsumerBase<T>`: если исключение уже записано, консьюмер пишет строку `Debug` без исключения
  (`EventId 2015`: событие, попытка и указание, что исключение в логе `LoggingBehavior`), иначе пишет `Error` со стеком,
  как раньше (`2014`).

Так точнее, чем «в конвейере есть `LoggingBehavior`». Исключение вне команды (захват, `ToCommand`, хранилище отметок) и
команда без `LoggingBehavior` по-прежнему дают строку консьюмера.

Тест на Postgres: триггер отказывает при вставке посылки, команда консьюмера падает на коммите, Wolverine повторяет. От
консьюмера ни одной строки `Error`, от `LoggingBehavior` по одной со стеком на попытку. Строку EF Core
(«An exception occurred in the database while saving changes») этот поток не трогает: понижены только проигранные
гонки (поток contention), любая другая ошибка БД остаётся у EF `Error`. Об этом развилка 2.

## Ломающие изменения (до/после, англ., для `docs/migrations/0.4-to-0.5.md`, раздел preview.9 → preview.10)

**Marten: saving the session while a command runs throws.**

```csharp
// Before: committed the command's transaction halfway — the SQL and documents stayed even if the command then refused
public async Task<AppResult> HandleAsync(ImportNotes command, CancellationToken ct)
{
    session.Store(new Note(command.Id, command.Text));
    await session.SaveChangesAsync(ct);
    return Result.Ok;
}

// After: store and return; the unit of work commits when the handler returns
public Task<AppResult> HandleAsync(ImportNotes command, CancellationToken ct)
{
    session.Store(new Note(command.Id, command.Text));
    return Task.FromResult<AppResult>(Result.Ok);
}
```

Outside a command (a migration, a seeding job, a test's arrange step) `session.SaveChangesAsync()` works as before.

**Bodiless 5xx other than 500 and 503: `general.server.failed`.**

```jsonc
// Before: an endpoint answered 501 without a body
{ "success": false, "errors": [{ "code": "general.server.internal-error", "details": {} }] }
// After
{ "success": false, "errors": [{ "code": "general.server.failed", "details": { "status": 501 } }] }
```

**`general.response.empty` and `general.remote.unknown-error` are 502 (were 400).** A handler that passes a
`ServiceHttpClient` result on now answers 502: the remote service failed, not the client's request. A client that
branched on 400 for these codes branches on the code instead.

**Consumer logs.** With `AddLoggingBehavior()` a command's exception inside a consumer is one `Error` line (the
behavior's); the consumer's line for it is `Debug` (event id 2015) without the exception. Alerts on event id 2014 for
such failures move to the behavior's event id 1004.

## Что поменять в скилле (`skills/koto/**`, интегратору)

- `references/dotnet-service.md:150`, после «Never call `db.SaveChangesAsync()` in a handler: change aggregates,
  `TransactionBehavior` commits.» добавить: «On Marten `session.SaveChangesAsync()` inside a command throws: the save
  is the commit of the command's transaction.»
- `references/error-model.md`, таблица «HTTP status» (строки 86–100):
  - строку `| an answer no endpoint wrote (401, 403, unknown route 404, 405, 415, 429) | … |` заменить на
    `| an answer no endpoint wrote (401, 403, unknown route 404, 405, 415, 429, 500, 503) | its own status, general.request.*, general.route.not-found, …; another 4xx general.request.refused, another 5xx general.server.failed, the status in details.status |`;
  - перед строкой `code starts with general. …` вставить
    `| the library's own codes, by the whole code: general.server.failed 500, general.response.empty and general.remote.unknown-error 502 | 500 / 502 |`.
- `references/dotnet-service.md:286` (Calling another service), после «`general.remote.rate-limited` (429)» добавить:
  «; an empty success where a value is expected is `general.response.empty` and a malformed remote code
  `general.remote.unknown-error`, both 502».
- Рецепт C12 — в раздел Infrastructure (EF Core) `references/dotnet-service.md` (после строки 150):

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

  И строка под ним (решение C12): «Tightening a value's rule makes old rows unreadable: migrate the data to the new
  rule before you release it.»
- Строку про логи консьюмера, если она есть в `references/` (сейчас не нашёл), сформулировать так: «With
  `AddLoggingBehavior()` a failed command in a consumer is one `Error` line, the behavior's.»

## Тексты для чужих файлов

- **`src/Koto.Infrastructure.EFCore/README.md`** (раздел про модель и конвертеры), рецепт C12 тот же, что в скилле,
  с абзацем: «KOTO005 reports `Email.Create(v).Value` inside `HasConversion`: a converter is an expression tree, so a
  statement that checks the result does not fit. Restore the value in a static method that checks it and throws on
  broken data; the converter calls the method. Tightening a value's rule makes old rows unreadable: migrate the data to
  the new rule before you release it.» (Текст рецепта — из `r4-testing-map.md`; строка про миграцию — решение C12.)
- **`docs/migrations/0.4-to-0.5.md`**, раздел preview.9 → preview.10: четыре пункта из «Ломающих изменений» выше.
- **`src/Directory.Build.props`, `PackageReleaseNotes`**: «Marten: session.SaveChangesAsync() inside a command throws.
  API: a bodiless 5xx other than 500/503 is general.server.failed (status in details); general.response.empty and
  general.remote.unknown-error are 502. Consumers: a command's exception is one Error line (LoggingBehavior.HasLogged).»
- **`PLAN.md`**: строка истории раунда 4 с теми же пунктами.
- **`CLAUDE.md`**: в абзаце про HTTP-статус («HTTP-статус — грубый класс только по коду…») к перечислению можно добавить
  «`general.response.empty`/`general.remote.unknown-error` 502»; иначе не затронут.

## Развилки для владельца

1. **Класс `general.server.failed` в классификаторе.** Код несёт переменный статус, поэтому одного точного статуса у
   него нет. Поставил 500 (класс «сбой сервера»), а не 400, который дало бы правило `general.*`: 400 значило бы «запрос
   не понят», это неправда. Датчик сверяет у таких кодов `details.status` и класс. Альтернатива: оставить 400, как у
   `general.request.refused`, и сверять только `details.status`. Рекомендую как сделано.
2. **Строка EF Core при сбое коммита.** C11 закрыт для строк Koto: одна строка `Error` на попытку. EF Core пишет ещё свою
   строку `Error` о любой ошибке БД, кроме проигранных гонок (их понизил поток contention). Варианты: (а) оставить:
   это лог провайдера, сервис настраивает его сам (`Microsoft.EntityFrameworkCore.Update`); (б) понижать в
   `LostRaceLogging` все ошибки сохранения внутри транзакции команды, раз их пишет `LoggingBehavior`. Но без
   `LoggingBehavior` ошибка тогда пропадёт из лога. Рекомендую (а).
3. **Публичный `LoggingBehavior.HasLogged(Exception)`.** Нужен консьюмеру из другого пакета, а у `Koto.Application` нет
   `InternalsVisibleTo`. Альтернатива без публичного API — договорённость через `Exception.Data` по строковому ключу,
   но она видна в логах как свойство исключения и не типизирована. Оставил метод.

## Чужие файлы

- `src/Koto.Application/Pipeline/LoggingBehavior.cs` и `src/Koto.Application/README.md` (строка таблицы): метка «записано»
  и `LoggingBehavior.HasLogged`. Без них C11 не сделать, см. развилку 3. Тест — `tests/Koto.Application.Tests/PipelineBehaviorTests.cs`.
- `src/Koto.Application/Errors/ErrorHttpStatus.cs` и `tests/Koto.Application.Tests/ErrorHttpStatusTests.cs`: классификатор
  выделен потоку брифом («классификатор/коды `general.*`»).
- `src/Koto.Api.AspNetCore/{KotoStatusCodeResponse.cs, KotoApiOptions.cs, README.md}`,
  `tests/Koto.Api.AspNetCore.Tests/LibraryStatusSensorTests.cs`: коды `general.*` (по брифу).
- `src/Koto.Infrastructure.Http/{ServiceHttpClient.cs, HttpErrors.cs, RemoteError.cs, README.md}`,
  `tests/Koto.Infrastructure.Http.Tests/StatusClassTests.cs`: по брифу.
- `src/Koto.Messaging.Wolverine/README.md` (абзац «Logs and metrics»), `tests/Koto.Messaging.Wolverine.Tests/IntegrationEventConsumerBaseTests.cs`,
  `tests/Koto.Messaging.Wolverine.Postgres.Tests/Discovery/NotYetLogTests.cs`.
- `skills/**`, `docs/migrations/**`, `PLAN.md`, `CLAUDE.md`, `src/Directory.Build.props` не тронуты, тексты выше.

## Что удалено / объём

- `src`: +150 / −39 (15 файлов вместе с README), из них `.cs` +128 / −29. Удалено: флаг `_written` трекера Marten
  (заменён флагом «сохраняет единица работы»), исключение 5xx в датчике статусов и ветка `>= 500 → ServerError`.
- Новых способов сделать то же самое нет: `general.server.failed` закрывает случай, у которого кода не было.

## Проверки

- `dotnet build Koto.slnx`: 0 предупреждений, 0 ошибок.
- `dotnet test Koto.slnx` целиком: 17 проектов, **1194 прошли, 0 упали, 1 пропущен** (пропуск в `Koto.Testing.Tests` был и на базе;
  на базе было 1180). Postgres через Testcontainers, контейнеры убраны (Ryuk).
- `python3 scripts/sync-snippets.py --check`: `out of date: nothing`.
- `python3 scripts/check-skill-names.py`: красный на тех же трёх строках, что и на базе (`FakeRepository`,
  `FakeIntegrationEventPublisher` в `references/dotnet-service.md:46` и `references/workflow.md:31`). Их убирает правка
  скилла интегратором из `r4-testing-map.md`; этот поток новых имён в скилл не добавляет.

---

# Решения владельца 5 (пункты 1, 2, 6)

Ветка `fix/rv4-misc` от `b55075a` (`fix/review-2026-12`, 1291 тест), три коммита: `a92fb5a` (пункты 1 и 2), `106804a`
(пункт 6), затем этот отчёт. Порядок, как просил владелец: 1 и 2, потом удаление.

| Пункт | Что сделано | Тест |
|---|---|---|
| 1, (а) | `UseKotoInProcessMessaging` разрешает service location для интерфейсов `AddServiceHttpClient`. Список читается, когда все регистрации уже сделаны, поэтому порядок регистраций не важен | `ServiceHttpClientInWolverineHandlerTests`: теория, клиент зарегистрирован до и после `UseWolverine`. До исправления — `InvalidServiceLocationException` на первом сообщении |
| 1, датчик | `Koto.Testing.Integration`: `services.CompileWolverineHandlersOnStart()`. При старте тестового хоста собирает код каждого обработчика Wolverine: цикл `HandlerFor` по `HandlerGraph.Chains`, как в разделе Testing документации Wolverine. Если код не собирается, хост не стартует | `WolverineHandlersOnStartTests`: без датчика хост с непрозрачной зависимостью стартует; с датчиком падает с именем сообщения; хороший хост стартует. Датчик зарегистрирован до `UseWolverine` |
| 2 | `ToCommandAsync(event, ct)` → `ValueTask<ICommandBase>` вместо `ToCommand`. Отметка попадает в поток только на время отправки возвращённой команды. Коммит внутри `ToCommandAsync` — исключение | Postgres: `A_commit_inside_ToCommandAsync_throws_and_nothing_of_the_message_commits` (ничего не зафиксировано, текст в логе). Модульный: `A_consumer_calls_another_system_then_sends_the_outcome_once` (успех и отказ, повтор не вызывает систему снова) |
| 6 | `INonTransactionalCommand` удалён. Коммит `IUnitOfWork.CommitAsync` хендлером во время команды — исключение на EF, Marten и в памяти | `CommitInTheHandlerTests` (EF, Postgres), `SaveInsideTheCommandTests.A_commit_of_the_unit_of_work_from_the_handler_throws…` (Marten), `InMemoryFailedCommitTests.A_commit_from_the_handler_throws…`. До исправления: на EF и Marten первая половина фиксировалась |

## 1. Клиенты `AddServiceHttpClient` в обработчиках Wolverine

- `Koto.Infrastructure.Http` при регистрации клиента кладёт в `IServiceCollection` `internal sealed record
  ServiceHttpClientRegistration(Type Interface)`. Зависимости от Wolverine у пакета нет.
- `KotoPoliciesLast` — расширение `IAsyncWolverineExtension`, Wolverine применяет его при старте рантайма, после всех
  регистраций. Оно находит эти записи по полному имени типа и вызывает
  `opts.CodeGeneration.AlwaysUseServiceLocationFor(type)`. Так `ICqrsDispatcher` уже работает. Пакет
  `Koto.Messaging.Wolverine` не ссылается на `Koto.Infrastructure.Http`. Связь по имени держит тест: переименование
  ломает его.
- Датчик подключается одним вызовом и стоит рядом с `AddHeaderTestAuthentication()` (README `Koto.Testing.Integration`).
  Это `IHostedLifecycleService.StartedAsync`: он работает после старта всех служб, поэтому порядок регистраций не
  важен. Пакет теперь зависит от `WolverineFx` 6.66.1. Для генерации кода в тесте нужен `WolverineFx.RuntimeCompilation`,
  как и сейчас в сервисах Koto.

## 2. `ToCommandAsync`

```csharp
// Простой консьюмер — одна строка (для скилла и README):
protected override ValueTask<ICommandBase> ToCommandAsync(PaymentProcessed payment, CancellationToken ct) =>
    new(new MarkOrderPaidCommand(payment.OrderId));

// Консьюмер саги: внешний вызов до команды, исход — команда.
protected override async ValueTask<ICommandBase> ToCommandAsync(HoldRequested requested, CancellationToken ct)
{
    var hold = await wallet.HoldAsync(requested.ParticipationId, requested.Amount, ct);   // Idempotency-Key: id намерения
    return hold.IsSuccess
        ? new ConfirmHold(requested.ParticipationId)
        : new RefuseHold(requested.ParticipationId, hold.FirstError);
}
```

- Порядок в `HandleAsync`: захват → продление (`ClaimRenewal`) → `ToCommandAsync` → отправка команды. Отметка «обработано»
  попадает в поток через `ConsumedMessageMark.WhileSending` уже после возврата из `ToCommandAsync`. Захват продлевается
  и на время внешнего вызова.
- Коммит внутри `ToCommandAsync`: пока он выполняется, в потоке стоит флаг. Участник коммита `ConsumedMessageMark`
  бросает `InvalidOperationException` прямо в транзакции коммита, и она откатывается. Текст: «Koto: a command committed
  while {Consumer}.ToCommandAsync ran. A consumer's message commits once, with the command ToCommandAsync returns…».
  Это и есть датчик «в потоке консьюмера ровно один коммит». Он срабатывает на EF и Marten (участники коммита).
  Хранилище в памяти `Koto.Testing` участников не вызывает.
- Все консьюмеры в тестах и фикстурах переведены на новую форму. В `samples/` консьюмеров нет.

### Как перевести консьюмер пробы saga-probe (для перемера kill -9: сценарии 3, 3b, 4)

Сейчас `HoldRequestedConsumer` — обычный обработчик Wolverine (`saga-probe-report.md`, «Консьюмер»). На новой форме:

```csharp
public sealed class HoldRequestedConsumer(
    IWallet wallet, TimeProvider time, ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<HoldRequested>> logger)
    : IntegrationEventConsumerBase<HoldRequested>(dispatcher, store, logger)
{
    public static TimeSpan Deadline { get; set; } = TimeSpan.FromMinutes(2);

    protected override async ValueTask<ICommandBase> ToCommandAsync(HoldRequested e, CancellationToken ct)
    {
        var hold = await wallet.PlaceHoldAsync(e.UserId, e.Coins, e.Key, ct);
        if (hold.IsSuccess)
            return e.Purpose == HoldPurpose.Deposit
                ? new ConfirmDepositCommand(e.MeetupId, hold.Value)
                : new ConfirmEntryHoldCommand(e.MeetupId, e.IntentId, hold.Value);
        if (IsRefusal(hold.FirstError) || time.GetUtcNow() - e.OccurredAt > Deadline)
            return e.Purpose == HoldPurpose.Deposit
                ? new RefuseDepositCommand(e.MeetupId, CodeOf(hold.FirstError))
                : new RefuseEntryHoldCommand(e.MeetupId, e.IntentId, CodeOf(hold.FirstError));
        throw new HoldNotPlacedYetException(...);   // недоступность: повтор по политике Koto, как было
    }
}
```

- Ручную проверку `general.aggregate.conflict` после `SendAsync` убрать: консьюмер Koto сам повторяет сообщение без
  отметки и пишет `Warning` без стека.
- `HoldReleaseRequestedConsumer` переводится так же: `ReleaseHoldAsync` в `ToCommandAsync`, возвращается
  `MarkHoldReleasedCommand`.
- Обход `opts.CodeGeneration.AlwaysUseServiceLocationFor<IWallet>()` больше не нужен: это пункт 1.
- Регистрация: `services.AddPostgresProcessedMessageStore(connectionString)` (таблица в базе команды), если её ещё нет.
- Что мерить: 3 (kill -9 после холда, до подтверждения), 3b (после фиксации подтверждения), 4 (после фиксации
  намерения), в Balanced и в Solo. При 3b теперь ожидается пропуск дубликата, без второго вызова кошелька: отметка
  зафиксирована вместе с подтверждением. По коду в Solo повтор ждёт, пока истечёт захват погибшей копии. Срок захвата
  1 мин, но копия с тем же id конверта перехватывает его через половину срока. Значит, ожидание 10–30 с, а не 2–5 с.
  В README `Koto.Messaging.Wolverine` пока нет цифры: её впишет интегратор по замеру saga-probe. Строка: «After a crash a
  redelivered message waits for the claim of the dead copy: {N} s in Solo, measured».

## 6. Удаление `INonTransactionalCommand`

- Удалены интерфейс и `NonTransactionalCommandTests`. `TransactionBehavior` оборачивает каждую команду. Из анализатора
  убрана ветка «команда без транзакции» (`Handles` теперь `bool`), из KOTO007 — совет «make the command
  INonTransactionalCommand». Из стартовой проверки (`IUnitOfWork` без `AddTransactionBehavior()`) убрана фраза. В
  README пакетов (Application, Domain, Http, EF, Marten) не осталось ни одного упоминания. В `src` остался один — текст
  события 1102 в `TransactionBehavior.cs:337`, см. ниже.
- Новый датчик: `CommandTransaction.EnsureTheCommandCommits()`. Его вызывает `CommitAsync` единиц работы EF, Marten и
  `InMemoryUnitOfWork`. Перед своим коммитом поведение ставит попытке разрешение на один коммит. Любой другой коммит в
  потоке открытой транзакции команды бросает исключение: от хендлера, от обработчика доменного события, второй коммит.
  Текст: «Koto: IUnitOfWork.CommitAsync was called by {Handler} while the transaction of {Command} is open. The transaction
  commits when the handler returns a success and rolls back on a refusal (TransactionBehavior); a commit in the middle
  would commit half the command. Return the result instead. A write that must survive a refusal belongs to a success:
  return an outcome that says what happened, and let the endpoint answer it with the refusal.» Исключение летит до
  `try` в `CommitAsync`, поэтому всю транзакцию команды откатывает поведение.
- Ветка «команда коммитит сама» убрана из поведения и стартовой проверки. В `EfCoreUnitOfWork.CommitAsync` остаётся
  `_transaction ??= BeginTransactionAsync` для коммита вне команды (тест кладёт данные напрямую). Комментарий больше не
  говорит о команде. Развилка 2.
- Тест Marten `CommandRepeatTests`: «соперник» (другой запрос) коммитил из хендлера в том же async-потоке. Теперь он
  запускается в своём потоке (`ExecutionContext.SuppressFlow` + `Task.Run`), как настоящий запрос.

### Договорённость с потоком http-sensor (текст события 1102)

Текст 1102 по брифу меняет поток http-sensor. Я его не трогал. В нём остался хвост «…or the command is an
INonTransactionalCommand». Это строка без ссылки на тип, сборка с ней проходит. Прошу поток http-sensor (или
интегратора при слиянии) закончить фразу на «…a call to another system belongs before or after the command». Тогда в
`src` не останется ни одного упоминания.

### Руководство миграции (англ., `docs/migrations/0.4-to-0.5.md`, раздел preview.9 → preview.10, интегратору)

> ### `INonTransactionalCommand` is gone
>
> Every command runs in the transaction of `TransactionBehavior`, and only the behavior commits: `IUnitOfWork.CommitAsync`
> called by a handler (or a domain event handler) while the command runs throws, on EF Core, Marten and the in-memory
> store. On EF Core such a call committed the first half of the command, and the behavior opened a second transaction
> for the rest. **A command that writes nothing is a query**: make it an `IQuery<T>`.
>
> | # | Case | Why it was non-transactional | Now |
> |---|---|---|---|
> | 1 | Join a meetup with a wallet hold | hold before the commit, compensation in `catch` | the command records the intent; a domain event handler publishes `HoldRequested`; a consumer places the hold in `ToCommandAsync` and returns `ConfirmEntryHold` / `RefuseEntryHold` |
> | 2 | Create a meetup with the host's deposit | deposit before the commit, compensation | the same road: `DepositRequested` → `ConfirmDeposit` / `RefuseDeposit` |
> | 3 | Verify an OTP code | the attempt counter must survive a wrong code | a command with an outcome: a wrong code is a success (`CodeNotAccepted`), the counter commits with it; the endpoint's `Answer` turns it into the refusal |
> | 4 | Request an OTP code | the mail strictly after the commit | the command returns `OtpIssued`; the mail is sent in `AfterAsync`; the answer is `NoBody` (204) |
> | 5 | Refresh a token | revoking the family on reuse must survive the refusal | a command with an outcome `ReuseDetected`; the refusal comes from `Answer` |
> | 6 | Import the top games from BGG | an HTTP call outside the transaction | the caller reads BGG first and sends `ImportGames(games)`; from an endpoint: a command publishes `BggImportRequested`, a consumer reads BGG and sends `ImportGames` |
> | 7 | Post a chat message | broadcast and push after the commit; push writes to the database | the command is transactional; the hub broadcasts after it; push is a consumer of `ChatMessagePosted` that sends `DeactivateDevices` |
> | 8 | Sign in | the command only reads | a query: `SignInQuery : IQuery<Guid>` with `QueryEndpoint<SignInQuery, Guid>` on `Post("/auth/sign-in")`. An empty transaction would hold a connection while the password is hashed |
>
> ```csharp
> // Before
> public sealed record SignInCommand(string Email, string Password) : ICommand<Guid>, INonTransactionalCommand;
> public sealed class SignInHandler(…) : ICommandHandler<SignInCommand, Guid> { … }
> public sealed class SignInEndpoint : CommandEndpoint<SignInCommand, Guid> { public override void Configure() => Post("/auth/sign-in"); }
>
> // After: a command that writes nothing is a query
> public sealed record SignInQuery(string Email, string Password) : IQuery<Guid>;
> public sealed class SignInHandler(…) : IQueryHandler<SignInQuery, Guid> { … }   // the same body
> public sealed class SignInEndpoint : QueryEndpoint<SignInQuery, Guid>
> {
>     public override void Configure() => Post("/auth/sign-in");   // the body binds as for any POST
> }
> ```
>
> Code for cases 1–7: the saga recipe in the skill and `saga-probe-report.md`.

## Ломающие изменения (англ., для руководства миграции и `PackageReleaseNotes`)

- **`IntegrationEventConsumerBase<T>.ToCommand` → `ToCommandAsync`.**
  ```csharp
  // Before
  protected override ICommandBase ToCommand(PaymentProcessed payment) => new MarkOrderPaidCommand(payment.OrderId);
  // After
  protected override ValueTask<ICommandBase> ToCommandAsync(PaymentProcessed payment, CancellationToken ct) =>
      new(new MarkOrderPaidCommand(payment.OrderId));
  ```
  A call to another system whose outcome the service stores goes into `ToCommandAsync`, before the command. A command
  sent (and committed) from `ToCommandAsync` instead of returned throws.
- **`INonTransactionalCommand` is removed; `IUnitOfWork.CommitAsync` from a handler throws** (table above).
- **`Koto.Testing.Integration` depends on `WolverineFx`** and gains `CompileWolverineHandlersOnStart()`.
- Not breaking: a client of `AddServiceHttpClient` works as a constructor parameter of a Wolverine handler or consumer;
  `opts.CodeGeneration.AlwaysUseServiceLocationFor<IClient>()` written as a workaround can go.

## Что поменять в скилле (`skills/koto/**`, интегратору)

- `SKILL.md:123` (правило 12): «call other systems before or after the command (or `INonTransactionalCommand`)» →
  «call other systems before or after the command: the caller passes the answer into the command, or a consumer calls
  the system in `ToCommandAsync` and returns the outcome as a command».
- `references/dotnet-service.md:33`: из строки `Koto.Application` в таблице `using` убрать `INonTransactionalCommand`.
  После этого `check-skill-names.py` больше не ругается на это имя: две из его красных строк — эти.
- Консьюмер, одной строкой (везде, где сейчас `ToCommand`):
  `protected override ValueTask<ICommandBase> ToCommandAsync(PaymentProcessed payment, CancellationToken ct) => new(new MarkOrderPaidCommand(payment.OrderId));`
- Рецепт саги (абзац «A call to another system whose outcome must be stored» из `saga-probe-report.md`): «a consumer
  calls the other system» → «a consumer (`IntegrationEventConsumerBase<T>`) calls the other system in `ToCommandAsync`
  with the intent's id as the idempotency key and returns one command: confirm or refuse». Добавить: «Nothing in
  `ToCommandAsync` commits; a client of `AddServiceHttpClient` is an ordinary constructor parameter».
- Правило: «A command that writes nothing is a query (`IQuery<T>`, `QueryEndpoint` may use `Post`)».
- Тесты сервиса: «Call `services.CompileWolverineHandlersOnStart()` in the test host: a Wolverine handler that cannot be
  built fails the test at start, not on its first message».

## Тексты для чужих файлов (решения 5)

- **`PLAN.md`:** «Решения владельца 5 (поток misc): консьюмер — `ToCommandAsync`, внешний вызов до команды, коммит
  внутри — исключение; клиенты `AddServiceHttpClient` в обработчиках Wolverine без service-location-обхода; датчик
  `CompileWolverineHandlersOnStart` в Koto.Testing.Integration; `INonTransactionalCommand` удалён, коммит из хендлера —
  исключение на EF, Marten и в памяти».
- **`CLAUDE.md`, абзац «Конкуренция»:** «…команда, которая коммитит сама, — `INonTransactionalCommand`» → «коммитит
  только `TransactionBehavior`: `IUnitOfWork.CommitAsync` из хендлера — исключение; команда, которая ничего не пишет, —
  запрос». Абзац «События»: «`IntegrationEventConsumerBase<T>.ToCommand`» → «`.ToCommandAsync` (внешний вызов — до
  команды)».
- **`src/Directory.Build.props` (`PackageReleaseNotes`):** «IntegrationEventConsumerBase.ToCommandAsync replaces ToCommand;
  INonTransactionalCommand removed, a commit from a handler throws; Koto.Testing.Integration: CompileWolverineHandlersOnStart.»
- **README `Koto.Messaging.Wolverine`:** цифра восстановления после kill -9 в Solo — по замеру saga-probe (см. выше).

## Развилки (решения 5)

1. **Форма одной строки.** `ValueTask<ICommandBase>` и `=> new(new X(...))` — без вспомогательного API. Варианты:
   (а) так, как сделано; (б) `Task<ICommandBase>` и защищённый помощник `Command(new X(...))`: читается лучше, но это
   ещё один член базового класса; (в) `Task.FromResult<ICommandBase>(new X(...))` — длинно. Рекомендую (а): строка одна,
   нового API нет. `async` без `await` не годится: предупреждение CS1998.
2. **Коммит вне команды.** `EfCoreUnitOfWork.CommitAsync` без `BeginTransactionAsync` по-прежнему открывает свою
   транзакцию, Marten и память — тоже. Внутри команды это уже невозможно (датчик). Варианты: (а) оставить для кода вне
   команды (тесты кладут данные напрямую, десятки вызовов в тестах и `Shop.Tests`); (б) коммит без
   `BeginTransactionAsync` — исключение на всех трёх. Тогда данные в тестах кладутся командами или через
   `BeginTransactionAsync`. Рекомендую (а): вне команды второй дороги нет, коммитить там больше нечему.
3. **Датчик Koto.Testing.Integration включается вызовом.** Своего тестового хоста у пакета нет (только
   `WebApplicationFactory` сервиса), поэтому датчик — `services.CompileWolverineHandlersOnStart()` рядом с
   `AddHeaderTestAuthentication()`. Варианты: (а) так; (б) включать его автоматически из `UseKotoInProcessMessaging` в
   `Development` — тогда это проверка старта и в обычном запуске разработчика, а не только в тесте. Рекомендую (а) по
   решению владельца («тестовый хост»).
4. **Датчик коммита смотрит на поток, а не на экземпляр единицы работы.** Коммит другой единицы работы (второй scope)
   внутри хендлера тоже бросает исключение. Это вторая транзакция рядом с транзакцией команды, то есть то же, что
   ловит KOTO008. Рекомендую оставить. Пришлось поправить один тест: соперник теперь работает в своём потоке.
5. **`CommandTransaction.EnsureTheCommandCommits()` публичный.** Единицы работы лежат в трёх пакетах, а
   `InternalsVisibleTo` между пакетами в репозитории нет. Вариант — `InternalsVisibleTo` для EF, Marten и Koto.Testing.
   Рекомендую публичный метод: он ничего не меняет вне команды, и собственная единица работы сервиса может его вызвать.

## Чужие файлы (решения 5)

- `src/Koto.Infrastructure.Http/ServiceCollectionExtensions.cs` (маркер регистрации) и его README (абзац о консьюмере) —
  пункт 1.
- `src/Koto.Testing/Fakes/InMemoryUnitOfWork.cs` (вызов датчика) и тест `InMemoryFailedCommitTests` — пункт 6, «как на EF и
  Marten».
- `src/Koto.Domain/README.md`: строка KOTO007 в таблице анализаторов.
- `src/Koto.Application/{README.md, CQRS/NestedCommandException.cs (RunningCommand)}` — датчик коммита.
- Тесты чужих областей, переведённые на `ToCommandAsync`: `tests/Fixtures/{Parcels,MessagingMistakes}`,
  `Koto.EventSourcing.Marten.Tests/MartenWithWolverineTests.cs`, `CommandRepeatTests.cs` (соперник в своём потоке),
  `Koto.Analyzers.Tests/HandlerDependencyTests.cs`, `Koto.Application.Tests/{DomainEventDispatcherTests,KotoStartupChecksTests}.cs`.
  В `Koto.Messaging.Wolverine.Tests.csproj` добавлена ссылка на `Koto.Infrastructure.Http`, версии `Microsoft.Extensions.*`
  подняты до 10.0.8: их тянет Http.
- `skills/**`, `docs/migrations/**`, `PLAN.md`, `CLAUDE.md`, `src/Directory.Build.props` не тронуты, тексты выше.

## Объём (решения 5)

- `src`: 22 файла, +280 / −73. Удалено: `INonTransactionalCommand`, ветка поведения для него, ветка анализатора, советы в
  KOTO007, стартовой проверке и четырёх README. Новое: `CompileWolverineHandlersOnStart`,
  `CommandTransaction.EnsureTheCommandCommits`, `ToCommandAsync` (заменил `ToCommand`, второго способа нет).

## Проверки (решения 5)

- `dotnet build Koto.slnx`: 0 предупреждений, 0 ошибок.
- `dotnet test Koto.slnx` целиком: 17 проектов, **1297 прошли, 0 упали, 1 пропущен** (пропуск в `Koto.Testing.Tests` был и
  на базе; на базе `b55075a` прошло 1291). Добавлено 11 тестов, удалено 5: `NonTransactionalCommandTests` (3), тест
  анализатора «non-transactional command may call another service», тест вложенной команды из нетранзакционной.
- `python3 scripts/sync-snippets.py --check`: `out of date: nothing`.
- `python3 scripts/check-skill-names.py`: красный на пяти строках. Две новые — `INonTransactionalCommand` в
  `SKILL.md:123` и `references/dotnet-service.md:33`, их убирает правка скилла выше. Три прежние (`FakeRepository`,
  `FakeIntegrationEventPublisher`) — из `r4-testing-map.md`.
- Контейнеры Testcontainers убрал Ryuk. `saga-probe-pg` и `japanese-learn-postgres` не мои, их не трогал. Ничего не
  запушено.
