# Поток http-scheduling: отчёт

Ветка `fix/rv-http-scheduling`, ADR-032 (HTTP) и ADR-032a (Quartz). Коммиты: `fix(http): …`, `fix(scheduling): …`,
`docs: …`.

## Находки

| Находка | Статус | Тесты |
|---|---|---|
| **B5** POST повторяется при 503 | Исправлено. Повторяются только GET/HEAD/OPTIONS/TRACE; POST/PUT/PATCH/DELETE — только с `Idempotency-Key` (`request.WithIdempotencyKey(key)`) | `ResilienceTests.A_POST_answered_with_503_reaches_the_server_once` (было 4 вызова, стал 1), `A_POST_with_an_idempotency_key_is_retried_with_the_same_key`, `A_GET_answered_with_503_is_retried` |
| **I6** удалённый 5xx/429 → 400 | Исправлено. Коды `general.remote.upstream-unavailable` (503), `-timeout` (504), `-failed` (502), `general.remote.rate-limited` (429, `retryAfterSeconds`); классы статусов добавлены в `KotoApiOptions.StatusCodeFor` | `StatusClassTests.Http_errors_map_to_their_status_class` (было 400), `ServiceHttpClientTests.Non_envelope_error_status_maps_to_its_remote_error`, `Rate_limited_keeps_the_remote_retry_after` |
| **I7** транспортные сбои → исключение/500, тайм-аут 30 с | Исправлено. `ReadResultAsync(Task<HttpResponseMessage>)` превращает `TimeoutRejectedException`, `BrokenCircuitException`, `HttpRequestException`, тайм-аут `HttpClient` в результат; отмена токена вызывающего пробрасывается. По умолчанию попытка 3 с, весь вызов 10 с; взаимодействие с повтором команды (ADR-029) описано в README пакета | `ResilienceTests.A_hanging_call_is_a_timeout_result_not_an_exception` (было `TimeoutRejectedException` через 30 с), `A_refused_connection_is_an_unavailable_result`, `An_open_circuit_is_an_unavailable_result`, `Cancellation_by_the_caller_is_thrown`, `Default_timeouts_stay_well_under_30_seconds`, `ServiceHttpClientTests.A_transport_failure_while_reading_is_a_failed_result`, `An_unexpected_exception_is_not_hidden` |
| **B6** `UseJobStore` не стартует | Исправлено. `Quartz.Serialization.SystemTextJson`, `SchedulerId = AUTO`, `PerformSchemaValidation`, создание таблиц `qrtz_*` на старте (`IF NOT EXISTS` под advisory lock; `createSchema: false` для миграций) | `ClusteredJobStoreTests.Two_schedulers_on_one_database_run_each_firing_once` (Testcontainers Postgres, два планировщика, cron каждую секунду: все срабатывания уникальны, разные instance id, кластер включён; было `SchedulerException: You must define object serializer…`), `Without_schema_creation_a_missing_schema_fails_the_start` |
| Найдено по ходу B6: повторное срабатывание при старте реплики | Исправлено. Штатный `ScheduleJob` Quartz DI перезаписывал триггер при старте каждой реплики, и срабатывание этой секунды выполнялось дважды (воспроизведено тем же тестом). Koto сам планирует задачи до старта Quartz и заменяет триггер, только если поменялся cron | `Two_schedulers_on_one_database_run_each_firing_once` |
| **M2** `JobKey` = имя класса | Исправлено. Ключ = `JobId` (читается из экземпляра в scope на старте), триггер `{JobId}.trigger`; одинаковые `JobId` — ошибка старта; неверный cron — ошибка регистрации | `RegistrationTests.The_job_key_is_the_JobId`, `Two_jobs_with_one_JobId_fail_the_start`, `An_invalid_cron_expression_fails_the_registration` |
| **M3** комментарий про `UseQuartzJobStore` | Исправлено (remarks `AddKotoScheduling` ссылаются на `UseJobStore`) | — |
| **I14** `BatchJobBase` | Исправлено. Наследует `ScheduledJobBase` (регистрация через `AddJob`, `[DisallowConcurrentExecution]`), keyset `FetchBatchAsync(TItem? after, …)`, отмена задачи пробрасывается, OCE элемента без отмены задачи — ошибка элемента | `BatchJobBaseTests.Processing_that_removes_items_from_the_selection_skips_nothing` (было `{1,2,3,7,8,9}`), `Cancellation_stops_the_job_instead_of_failing_every_remaining_item` (было: исключения нет), `An_item_timing_out_on_its_own_is_an_item_failure`, `A_batch_job_is_a_scheduled_job_that_never_runs_twice_at_once`, `RegistrationTests.The_job_key_is_the_JobId` (регистрирует `BatchJobBase`) |

Прогон: `dotnet build Koto.slnx` — 0 ошибок, 0 предупреждений. Тесты: `Koto.Infrastructure.Http.Tests` 42/42,
`Koto.Scheduling.Tests` 16/16 (кластерный тест прогнан 4 раза подряд), `Koto.Api.AspNetCore.Tests` 42/42,
`Koto.Api.FastEndpoints.Tests` 26/26. `python3 scripts/sync-snippets.py --check` — проходит (samples не трогал).

Не сделано и почему:
- Причина транспортного сбоя (текст исключения) не кладётся в `details`: это ушло бы клиенту в конверте вместе с
  внутренними адресами. Видна в логах/телеметрии конвейера устойчивости. Метрики ретраев по причине (I12) — поток
  наблюдаемости.
- Имя планировщика (`SchedulerName`) не делается уникальным для сервиса: README требует отдельную БД или схему Quartz
  на сервис. Автоматическое имя по сборке ломало бы кластер при переименовании сборки.
- Задачи, удалённые из кода, Koto из хранилища не удаляет (во время rolling update старая версия ещё может их
  выполнять); README объясняет, как удалить.

## Ломающие изменения

### Koto.Infrastructure.Http: `ReadResultAsync` takes the call in flight

```csharp
// before
var response = await Http.PostAsJsonAsync("/charges", body, ct);
return await ReadResultAsync<PaymentId>(response, ct);

// after: a timeout, an open circuit or a refused connection is now a failed Result, not an exception
return await ReadResultAsync<PaymentId>(Http.PostAsJsonAsync("/charges", body, ct), ct);
```

### Koto.Infrastructure.Http: POST/PUT/PATCH/DELETE are no longer retried

```csharp
// before: a POST answered with 503 was sent up to 4 times
// after: sent once; to allow retries, the receiving service must deduplicate by Idempotency-Key
var request = new HttpRequestMessage(HttpMethod.Post, "/charges") { Content = JsonContent.Create(body) }
    .WithIdempotencyKey($"order-{orderId}");
return await ReadResultAsync<PaymentId>(Http.SendAsync(request, ct), ct);
```

### Koto.Infrastructure.Http: new error codes for remote failures

| Before | After | Caller's status (before → after) |
|---|---|---|
| `HttpErrors.ServerUnexpected(int)` — `general.server.unexpected` | 503: `HttpErrors.UpstreamUnavailable(int?)` — `general.remote.upstream-unavailable`; 504: `HttpErrors.UpstreamTimeout(int?)` — `general.remote.upstream-timeout`; other 5xx: `HttpErrors.UpstreamFailed(int)` — `general.remote.upstream-failed` | 400 → 503 / 504 / 502 |
| `HttpErrors.HttpFailure(int)` — `general.server.http-error` | 429: `HttpErrors.RateLimited(int? RetryAfterSeconds)` — `general.remote.rate-limited`; 408: `UpstreamTimeout`; anything else: `UpstreamFailed` | 400 → 429 / 504 / 502 |
| (exception: `TimeoutRejectedException`, `BrokenCircuitException`, `HttpRequestException`) | `UpstreamTimeout(null)` / `UpstreamUnavailable(null)` | 500 → 504 / 503 |

```csharp
// before
if (result.FirstError is HttpErrors.ServerUnexpected) …
// after
if (result.FirstError is HttpErrors.UpstreamUnavailable or HttpErrors.UpstreamFailed or HttpErrors.UpstreamTimeout) …
```

### Koto.Infrastructure.Http: shorter default timeouts

Attempt 3 s (was 10 s), total 10 s (was 30 s), first retry delay 200 ms (was 2 s). A client that needs more:

```csharp
services.AddServiceHttpClient<IReportService, ReportClient>("reports", baseUrl, o =>
    o.Resilience = r => r.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(30));
```

### Koto.Api.AspNetCore: new status classes

`*.rate-limited` → 429, `*.upstream-unavailable` → 503, `*.upstream-timeout` → 504, `*.upstream-failed` → 502 (checked
before `general.*`). A domain code with one of these suffixes changes its status (was 400 for `general.*`, 422 otherwise).

### Koto.Scheduling: `BatchJobBase`

```csharp
// before
public class SyncProductsJob(ILogger<BatchJobBase<ProductDto>> logger) : BatchJobBase<ProductDto>(logger)
{
    protected override Task<IReadOnlyList<ProductDto>> FetchBatchAsync(int offset, int batchSize, CancellationToken ct)
        => _api.GetProductsAsync(offset, batchSize, ct);
}
// could not be registered with AddJob<SyncProductsJob>(…)

// after: a ScheduledJobBase, keyset paging, TItem must be a class
public class SyncProductsJob(ILogger<ScheduledJobBase> logger) : BatchJobBase<ProductDto>(logger)
{
    protected override Task<IReadOnlyList<ProductDto>> FetchBatchAsync(ProductDto? after, int batchSize, CancellationToken ct)
        => _api.GetProductsAfterAsync(after?.Id, batchSize, ct);   // WHERE id > @after ORDER BY id LIMIT @batchSize
}
scheduling.AddJob<SyncProductsJob>("0 */15 * * * ?");
```

`ExecuteAsync` is sealed in `BatchJobBase`. Cancellation now ends the job (`OperationCanceledException`, logged as
"cancelled" by `ScheduledJobBase`) instead of failing every remaining item.

### Koto.Scheduling: the Quartz job key is `JobId`

```csharp
// before: job key DEFAULT.DigestJob, trigger DigestJob-trigger
// after:  job key DEFAULT.orders.send-daily-digest, trigger orders.send-daily-digest.trigger
```

In a clustered store the old job and trigger stay behind; delete them once:
`await scheduler.DeleteJob(new JobKey(nameof(DigestJob)));`. Two jobs with one `JobId` fail the start; an invalid cron
expression fails `AddJob`.

### Koto.Scheduling: `UseJobStore` works and creates the schema

```csharp
// before: failed at start ("You must define object serializer…"), tables had to be created by hand
scheduling.UseJobStore(connectionString);

// after: starts; qrtz_* tables are created if missing. With migrations / without DDL rights:
scheduling.UseJobStore(connectionString, createSchema: false);   // schema is validated at start
```

New package dependencies of `Koto.Scheduling`: `Quartz.Serialization.SystemTextJson` 3.18.1, `Npgsql` 10.0.3.

## Что поменять в скилле

- `SKILL.md` п. 20, `references/error-model.md` (строки про `ServiceHttpClient`), `references/dotnet-service.md`
  (Http ACL): `ReadResultAsync<T>(Http.GetAsync(…, ct), ct)` вместо `ReadResultAsync<T>(response, ct)`; транспортные
  сбои — тоже `Result`, `try/catch` вокруг HTTP-вызова не нужен.
- Новое правило: **запрос, который что-то меняет, повторяется только с ключом идемпотентности** —
  `request.WithIdempotencyKey(<id операции>)`, ключ — из операции (id заказа/платежа), а не `Guid.NewGuid()` на
  попытку. Механизм: предикат повтора в `AddServiceHttpClient` (тест `A_POST_answered_with_503_reaches_the_server_once`).
- Таблица статусов: `*.rate-limited` 429, `*.upstream-unavailable` 503, `*.upstream-timeout` 504, `*.upstream-failed`
  502 — теперь проверяется `KotoApiOptions.StatusCodeFor`. Правило «сбой зависимости не 400» — механизм.
- Правило про повтор команды: после конфликта `AddTransactionBehavior(maxAttempts)` (ADR-029) запускает хендлер
  заново, и HTTP-вызов уходит ещё раз. Ключ идемпотентности — из операции, тогда повтор безопасен.
- Планировщик: «несколько реплик ⇒ `UseJobStore`» (теперь реально работает и создаёт таблицы); `JobId` — ключ задачи,
  уникальный; пакетная задача — `BatchJobBase<TItem>` с keyset (`FetchBatchAsync(after, …)`), регистрируется
  `AddJob`, как обычная.
- Чек-лист миграции на следующую версию: пункты из раздела «Ломающие изменения».

## Чужие файлы

- `src/Koto.Api.AspNetCore/KotoApiOptions.cs` (поток app-api-domain): в `StatusCodeFor` добавлены 4 строки классов
  по суффиксу (`.rate-limited`, `.upstream-unavailable`, `.upstream-timeout`, `.upstream-failed`) перед проверкой
  `general.*`, плюс строка в XML-summary класса. Пример в XML-doc `Map(Func<Error,int?>)` и в README
  (`Map(e => e.Code.EndsWith(".rate-limited") ? 429 : null)`) теперь показывает уже встроенное поведение — его стоит
  заменить на другой пример, я не трогал, чтобы правка была минимальной.
- `src/Koto.Api.AspNetCore/README.md`: две строки в таблице статусов.
- `tests/Koto.Infrastructure.Http.Tests/Koto.Infrastructure.Http.Tests.csproj`: ссылка на `Koto.Api.AspNetCore`
  (тест классов статусов для ошибок `HttpErrors`).
- Не обновлены (вне владения, для интегратора): `docs/migrations/**`, `skills/koto/**`, `PLAN.md`; исторические
  планы `docs/packages/05-http.md`, `docs/packages/11-scheduling.md`, `docs/packages/16-error-model-envelope.md`
  упоминают старые сигнатуры и коды (`ServerUnexpected`, `FetchBatchAsync(int offset, …)`).
- `adr/ADR-019-http-integration-client.md`, `adr/ADR-014-quartz-scheduling.md`: добавлены разделы «Ревизия
  2026-12-10» со ссылками на ADR-032 / ADR-032a.

## После ребейза на `fix/review-2026-12`

Ребейз прошёл без конфликтов. Правки `KotoApiOptions` легли поверх изменений app-api-domain без изменений.
Абзац README про транзакцию переписан под ADR-029: транзакция во время хендлера больше не держится, но повтор команды
после конфликта повторяет HTTP-вызов, поэтому ключ идемпотентности строится из операции.

