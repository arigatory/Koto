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
