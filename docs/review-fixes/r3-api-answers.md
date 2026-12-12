# Поток api-answers, раунд 3 (ADR-041)

Ветка `fix/rv3-api-answers` от `d049ba7`. Решение: `adr/ADR-041-http-success-without-envelope.md` (статус «Принято»,
уточнено реализацией), пометка в `adr/ADR-026-error-model-and-envelope.md` §3.4.
Проверка: `dotnet build Koto.slnx --no-incremental` — 0 ошибок, 0 предупреждений; тесты `Koto.Api.AspNetCore.Tests` (78),
`Koto.Api.FastEndpoints.Tests` (66), `Koto.Infrastructure.Http.Tests` (50), `Koto.Testing.Tests` (149 + 1 пропущенный,
как на `d049ba7`), `Koto.Application.Tests` (170), `samples/Shop/Shop.Tests` (36) зелёные; `python3 scripts/sync-snippets.py --check`
проходит. Docker в этом потоке не нужен: пакеты API тестируются на `TestServer`, контейнеров не запускалось.
Эталон `Shop.Api` проверен вживую (`dotnet run`, curl): `POST /customers` → 200 `"<guid>"`, `GET /orders/{id}` → 200 с самим
`OrderDto`, `POST /orders/{id}/cancel` → 204, повторная отмена → 409 с прежним конвертом, `null`-тело → 400
`general.request.malformed`, `/orders/not-a-guid/cancel` → 400 `general.request.malformed` с `field: orderId`, `/nowhere` → 404
`general.route.not-found`, `DELETE /customers` → 405 `general.method.not-allowed`.

## Находки и пункты ADR-041 §6

| Пункт | Статус | Чем доказано |
|---|---|---|
| §6.1 Запрос и команда со значением: 200, тело — результат | Сделано: FE `Endpoint<TCommand, TResult>`, `Endpoint<TQuery, TResult>`; Minimal `TypedResults.Ok(value)`; MVC `controller.Ok(value)` | FE `HttpAnswersTests.A_query_answers_200_with_the_result_itself`, `.A_command_with_a_value_answers_200_with_the_value_itself`; AspNetCore `HttpAnswersTests.A_result_is_the_body` (Minimal, MVC); `ResultMappingTests` |
| §6.2 Команда без значения: 204 без тела | Сделано: FE `Endpoint<TCommand>` + `SendNoContentAsync`; `TypedResults.NoContent()`, `NoContentResult`; `ResolveStatusCode(AppResult)` на успехе 204 | FE `.A_command_without_a_value_answers_204_without_a_body`; AspNetCore `.No_value_is_204_without_a_body` |
| §6.3 Отказ побайтно прежний | Тест написан до изменений и прошёл на `d049ba7` | FE `.A_refusal_is_the_same_envelope_byte_for_byte` |
| §6.4 Привязка, валидатор, исключение — тот же конверт | Без изменений в коде; закреплено тестами (ключи конверта по порядку) | FE `.A_binding_failure_is_the_envelope`, `.A_validator_failure_is_the_envelope`, `.An_unhandled_exception_is_the_envelope` |
| §6.5 401, 403, 404 маршрута, 405, 415, 429 — конверт | Сделано: `UseStatusCodePages` с обработчиком Koto ставит `UseKotoExceptionHandler()` (а значит и `UseKotoApi()`); коды — таблица в ADR-041 §3.3. `HEAD` и 499 без тела, 304 не задевается | FE хост с аутентификацией, авторизацией (`Roles`), ограничителем частоты и маршрутами: `.A_request_without_credentials_is_the_envelope_with_401`, `…_403`, `…_404` (с корреляцией и временем), `…_405`, `…_415`, `Too_many_requests_is_the_envelope_with_429`, `.A_head_request_and_a_304_get_no_body`; AspNetCore `.An_answer_no_endpoint_wrote_is_the_envelope` (404, 405, 415) |
| §6.6 Два одинаковых GET — одинаковые байты | Сделано (в теле успеха нет времени и корреляции) | FE `.Two_identical_gets_answer_the_same_bytes` |
| §6.7 `ServiceHttpClient`: голый успех, 204, конверт отказа, конверт на 2xx, неразобранное тело по статусу | Код не менялся; добавлены сквозные тесты против хоста Koto | `KotoServerAnswersTests` (5 тестов) + прежние `ServiceHttpClientTests.Envelope_success_returns_result` и др. |
| §6.8 OpenAPI: успех — схема результата, отказ — общая схема конверта | Сделано метаданными эндпоинта Koto: 200 `TResult` или 204; 400 и 500 — `Envelope<object?>`. Генератор OpenAPI в тестах не подключён — проверяются `IProducesResponseTypeMetadata`, из которых его строит ApiExplorer | FE `.The_endpoint_declares_the_result_on_success_and_the_envelope_on_failure` |
| §6.9 Клиент на TypeScript по скиллу | Дело интегратора вместе со скиллом | — |
| Риск 2: результат, похожий на конверт | Сделано: `ResultShapes.ShouldNotLookLikeTheEnvelope(assembly)` в `Koto.Testing/Architecture/ResultShapes.cs` | `ResultShapesTests` (2) |
| review3-core Н-1: тело `null` в FE обходит строгую привязку | Исправлено: `RequestDeserializer` превращает `null` в `JsonException` → `general.request.malformed` без поля, как в Minimal API; хендлер не вызывается | `StrictBindingEndpointTests.A_null_body_is_a_malformed_request_and_never_reaches_the_handler` (body-only, route+body, класс с `init`); Shop вживую |
| review3-core Н-3: `validation.binding.failed` на маршруте и query в FE | Исправлено: ошибка привязки FE (без `ErrorCode`) — `general.request.malformed` с полем, текст FE клиенту не уходит. Кода `validation.binding.failed` больше нет нигде | `.A_route_value_of_the_wrong_type_is_a_malformed_request_bound_to_its_field`, `.A_query_value_of_the_wrong_type_is_a_malformed_request_bound_to_its_field` |
| review3-core Н-4: значения словарей | Исправлено в `KotoJson` (все хосты): `null` в `Dictionary<string, string>` — `is-required` с полем `attrs[b]`; `Dictionary<string, string?>` допускает `null` | AspNetCore `StrictBindingTests.A_null_value_of_a_dictionary_of_non_nullable_values_is_named_by_its_key`; FE `.A_null_value_of_a_dictionary_of_non_nullable_values_is_required_with_its_key` |
| review3-core Н-4: GET-запросы | Исправлено для FastEndpoints: запрос без JSON-тела (GET, команда только из маршрута) проверяется пре-процессором `RequiredWithoutBody` — ненулевое свойство, которого нет ни в маршруте, ни в query, — `is-required` с полем; `T?`, параметр со значением по умолчанию и свойства с атрибутами привязки FE необязательны, `[BindFrom]` учитывается. Minimal API и MVC — см. «Расхождения» | `.A_query_value_a_get_must_carry_is_required` (3 случая), `.A_get_with_every_value_it_must_carry_is_dispatched_and_the_optional_ones_may_be_absent` |

Попутно: MVC `KotoModelState` ставил в конверт `correlationId: null`, теперь `CorrelationContext.Current`, как все остальные отказы.

## Ломающие изменения

**A success on HTTP is the result itself; a command without a value answers 204.**
```text
// before (0.5.0-preview.9 and earlier 0.5 previews)
HTTP 200  { "success": true, "result": { "id": "7c9e…", "name": "Top" }, "errors": [], "correlationId": "0f3c…", "timestamp": "…" }
HTTP 200  { "success": true, "result": null, "errors": [], … }          // void command
// after
HTTP 200  { "id": "7c9e…", "name": "Top" }
HTTP 204  (no body)                                                       // void command
// refusals are unchanged, byte for byte
HTTP 409  { "success": false, "result": null, "errors": [ … ], "correlationId": "0f3c…", "timestamp": "…" }
```

**Base endpoints declare the result, not the envelope.**
```csharp
// before
public abstract class QueryEndpoint<TQuery, TResult> : Endpoint<TQuery, Envelope<TResult>>
public abstract class CommandEndpoint<TCommand> : Endpoint<TCommand, Envelope<object?>>
// after
public abstract class QueryEndpoint<TQuery, TResult> : Endpoint<TQuery, TResult>
public abstract class CommandEndpoint<TCommand> : Endpoint<TCommand>           // FastEndpoints' Endpoint<TRequest, object>
// the same for CommandEndpoint<TCommand, TResult>, MappedCommandEndpoint<,>, <,,>, MappedQueryEndpoint<,,>
```
An endpoint of the service itself (a subclass) does not change; code that named `Endpoint<…, Envelope<T>>` does.

**Minimal API and MVC helpers return the result.**
```csharp
// before
IResult r = appResult.ToHttpResult(http);                 // JsonHttpResult<Envelope<T>>, 200
ActionResult<Envelope<T>> a = appResult.ToActionResult(this);
ActionResult<Envelope<object?>> v = AppResult.Ok.ToActionResult(this);
// after
IResult r = appResult.ToHttpResult(http);                 // Ok<T> (200) / NoContent (204) / JsonHttpResult<Envelope<object?>> on failure
ActionResult<T> a = appResult.ToActionResult(this);       // OkObjectResult / ObjectResult with the envelope
IActionResult v = AppResult.Ok.ToActionResult(this);      // NoContentResult / ObjectResult with the envelope
// ResolveStatusCode(AppResult) on success: 204 (was 200); ResolveStatusCode(AppResult<T>): still 200
```

**Answers no endpoint wrote are the envelope.** `UseKotoExceptionHandler()` (and `UseKotoApi()`, which calls it) now also
puts `UseStatusCodePages` in the pipeline:
```text
// before: empty body                          // after
401 (authentication)                           { "success": false, …, "errors": [{ "code": "general.request.unauthorized", … }] }
403 (authorization)                            general.request.forbidden
404 (unknown route)                            general.route.not-found
405 / 415                                      general.method.not-allowed / general.media-type.unsupported
429 (rate limiter)                             general.request.rate-limited
another 4xx / 5xx without a body               general.request.refused (details.status) / general.server.internal-error
```
Call it before `UseRouting()` and authentication, as before. A `HEAD` request still gets no body.

**One code for a request FastEndpoints could not bind.**
```text
// before                                            // after
POST /orders/not-a-guid/cancel → validation.binding.failed, FE's text      general.request.malformed, field "orderId"
GET /orders?page=x             → validation.binding.failed                 general.request.malformed, field "page"
POST /orders/{id}/cancel  null → 200, the handler got Reason = null        400 general.request.malformed, no field
POST /customers           null → 500 (NullReferenceException)              400 general.request.malformed, no field
```

**Strict binding covers dictionary values and requests without a body (FastEndpoints).**
```csharp
public sealed record TagCommand(Dictionary<string, string> Attrs) : ICommand;        // {"attrs":{"b":null}} → 400, field "attrs[b]"
public sealed record FindOrdersQuery(string Status, int Page, string? Tag, int Size = 20) : IQuery<…>;
// GET /orders?page=2 → 400 general.value.is-required, field "status" (was: the handler got Status = null)
// GET /orders?status=new → 400, field "page" (was: Page = 0); Tag and Size stay optional
```

### Что править в клиентах (не в этом репозитории)

- `rbg`, `mobile/src/api/client.ts:69` — обновление сессии требует конверт на успехе и после обновления сервера молча
  перестанет работать: читать тело 2xx как сам результат (`client.ts:122` уже так умеет). Поправить вместе с сервером.
- `rbg`, `backend/tests/Shared/EnvelopeHttpExtensions.cs` — помощники тестов разворачивают `result` из 2xx: читать тело как
  результат, 204 — без тела; конверт разбирать только на 4xx/5xx.
- `ai-ai-ai`, `backend/src/Repro.Api/Access.cs` — то же, что в ADR-041 «Негативные».
- Клиенты, которые ветвятся по `validation.binding.failed`, — код больше не приходит, его место занял
  `general.request.malformed` с полем.
- Сервисы, которые вызывают другой Koto-сервис через `ServiceHttpClient`, понимают обе версии без изменений: клиент
  читает и конверт, и голый результат (`KotoServerAnswersTests`). Но см. развилку 1.

## Что поменять в скилле

- `SKILL.md` конвенция 15: «**Clients** read a 2xx body as the result itself (204: no body) and the envelope only on 4xx/5xx:
  act on `errors[].code` and `details`, show `message` at `field`. The HTTP status says which; it is a coarse class.
  One `fetch` helper: `if (res.ok) return res.status === 204 ? undefined : res.json(); throw toEnvelope(await res.json().catch(() => null), res.status)` —
  a body that is not an envelope (a proxy's HTML) becomes an error from the status.»
- `SKILL.md`, таблица гарантий, строка «Presence of request values»: добавить «a value of `Dictionary<string, string>`; a GET's
  query string (FastEndpoints)»; строку «A body that cannot be read» расширить: «a body that cannot be read, `null` as the body,
  a route or query value not of its type | `general.request.malformed`».
- `references/error-model.md` §5: пример `HTTP 200 { "success": true, … }` заменить на `HTTP 200 { "id": "7c9e…", … }` и
  `HTTP 204`; строку «Success is wrapped too; a command without a value answers 200 with `result: null`» заменить на
  «On HTTP a success is the result itself, a command without a value answers 204; only a refusal is the envelope — also a
  401/403 from authentication, a 404 of an unknown route, 405, 415, 429 (`UseKotoApi` / `UseKotoExceptionHandler`).
  Other transports: `appResult.ToEnvelope(…)` is the whole answer.» В таблицу статусов добавить строку
  «an answer no endpoint wrote (401, 403, unknown route 404, 405, 415, 429) | its own status, `general.request.*`,
  `general.route.not-found`, …». Добавить правило риска 2/3: «A result is an object (not a bare array or primitive)
  and never has both `Success` and `Errors` — `ResultShapes.ShouldNotLookLikeTheEnvelope(assembly)`.»
- `references/error-model.md` §6: «Branch on `success`» → «Branch on the status: 2xx is the result, 4xx/5xx the envelope».
- `references/error-model.md` строка 136 (миграция): «void commands answer 200 instead of 204 and every body is the
  envelope (0.4)» — удалить; теперь 0.4 и 0.5 совпадают на успехе.
- `references/dotnet-service.md:168`: «a GET's query string is not checked that way — validate it» → «a request without a
  body (a GET) is checked against the route and the query string the same way (FastEndpoints)».
- `references/dotnet-service.md:173` комментарий `AddKotoApi()`: «// refusals as the envelope, status classes, correlation,
  exception response».
- `references/dotnet-service.md` раздел о тестах архитектуры (рядом с `Layers`): одна строка про
  `ResultShapes.ShouldNotLookLikeTheEnvelope(typeof(PlaceOrderHandler).Assembly)`.

## Что поменять в руководстве по миграции и README (интегратор)

- `docs/migrations/0.4-to-0.5.md`: пункт 1 вводной (стр. 26 «The HTTP response body changed shape, for success and failure
  alike, and void commands answer 200») → «The body of a refusal changed shape (the envelope); a success is still the bare
  DTO, and a void command still answers 204». Таблица стр. 876: строка «HTTP success» — одинаково в 0.4 и 0.5, удалить или
  отметить «unchanged». Раздел стр. 1110–1125 (тело успеха 0.5 в конверте) — удалить, оставить только конверт отказа.
  Добавить раздел «From 0.5.0-preview.9»: блоки из «Ломающих изменений» выше и одна строка для клиентов: «on 2xx the body is
  the result; the envelope comes only with a refusal». Строку о `validation.binding.failed` в таблице замен (стр. ~1426)
  оставить: теперь она верна и для маршрута/query FE.
- README `Koto.Api.FastEndpoints`: описание базовых эндпоинтов («responds with the Koto Envelope») → «answers the result itself
  (200) or 204, a refusal with the envelope»; стр. ~212 про `validation.binding.failed` — убрать оговорку; добавить, что
  `UseKotoApi()` оборачивает 401/403/404/405/415/429; строгая привязка GET. `<Description>` в `.csproj` пакетов
  («CQRS base endpoints responding with the Koto Envelope», «AppResult-to-IResult/ActionResult mapping into the Koto Envelope
  response») — в этом потоке не менялись, поправить вместе с README (это строки пакета, не код).
- README `Koto.Api.AspNetCore`: `ToHttpResult`/`ToActionResult` — результат / 204 / конверт отказа; `UseKotoExceptionHandler()`
  ставит и `UseStatusCodePages`; новые ошибки каталога (`NotSignedIn`, `NotAllowed`, `NoSuchRoute`, `MethodNotAllowed`,
  `MediaTypeNotSupported`, `TooManyRequests`, `RequestRefused`).
- README `Koto.Infrastructure.Http`: «A Koto envelope body is unwrapped» — дополнить: «a Koto service answers a success with the
  bare result (ADR-041); the client reads both, so services on different previews understand each other».
- `PackageReleaseNotes`: строка про ADR-041 и Н-1/Н-3/Н-4.

## Расхождения

1. **Коды для ответов не от эндпоинта — в `Koto.Api.AspNetCore`, а не в `Errors.General`.** Бриф и черновик ADR говорили
   «недостающие коды добавь в `Errors.General`». `Errors.General` живёт в `Koto.Domain`; 401, 405 и 415 — понятия HTTP,
   домену они не нужны, а их соседи `general.request.malformed` и `general.server.internal-error` уже лежат в
   `Koto.Api.AspNetCore`. `Koto.Domain` не менялся. ADR-041 §3.3 исправлен.
2. **Отдельного вызова для обёртки статусов нет**: `UseStatusCodePages` ставит `UseKotoExceptionHandler()` (имя
   осталось прежним, документация описывает обе части). Альтернатива — переименовать в `UseKotoErrorResponses()`: имя
   честнее, но это ломающее переименование в `rbg`/`Repro` и скилле. Не делал — см. развилку 3.
3. **Классификатор и обёртка статусов различаются для 405 и 415**: коды `general.method.not-allowed` и
   `general.media-type.unsupported` по `ErrorHttpStatus` дали бы 400 (`general.*`), а уходят со статусом, который поставил
   ASP.NET Core. Эти ошибки никогда не проходят через классификатор, поэтому расхождение видно только тому, кто сам вернёт
   их из хендлера. Карта домена их не показывает.
4. **Строгая привязка GET — только FastEndpoints.** Minimal API сам отвечает 400 на отсутствующий ненулевой query-параметр,
   но через `BadHttpRequestException` → `general.request.malformed` без поля, а не `is-required` с полем; MVC с `[FromQuery]`
   даёт ошибку `ModelState` без `$` → `general.request.malformed` с полем. Сводить их к `is-required` — отдельная работа
   (разбор текстов ASP.NET Core); в этом потоке не делалось.
5. **Пре-процессор `RequiredWithoutBody` ставится конфигуратором `AllowParameterlessRequests`**, а не
   `UseStrictBinding` (у FE одна точка на эндпоинт — `Configurator`). Через `UseKotoFastEndpoints`/`MapKotoFastEndpoints`
   включены обе, поэтому для приложения разницы нет; хост, который вызывает `UseStrictBinding()` без
   `AllowParameterlessRequests()`, проверки GET не получит.
6. **Карта домена (`DomainMap`, владение map-testing) статус успеха не показывает** ни до, ни после: таблица
   «Answer | HTTP» перечисляет только отказы. Бриф п. 9 просил «карта домена показывает 200 или 204». Предлагаемая правка
   для `src/Koto.Testing/Catalog/DomainMap.cs` `WriteUseCases`: после строки ``map.Append($" → `{Name(result)}`")``
   выводить ` — HTTP 200`, иначе (команда без значения) ` — HTTP 204`; регенерировать `samples/Shop/docs/domain-map.md`.
7. **`samples/Shop.WithoutKoto`** (сервис без Koto для сравнения) по-прежнему оборачивает успех в свой конверт
   (`Api/Envelope.cs`, `Api/Middleware.cs`). Файлы не в моём владении; для честного сравнения их стоит привести к ADR-041.
8. **Строки `src` выросли** (см. «Что удалено»): ADR-041 добавил обёртку статусов и 7 ошибок каталога, Н-4 — пре-процессор
   для GET. Решение 7 общих правил требует уменьшения по раунду в целом; в своём владении сократить больше не нашлось,
   кроме варианта 2 развилки 2.

## Развилки для владельца

1. **Отказ соседа, который сформировал не эндпоинт, `ServiceHttpClient` пробрасывает своему клиенту как свой.** Раньше 401,
   403, 404 маршрута, 405, 415 соседа приходили без тела → `general.remote.upstream-failed` (502). Теперь у них конверт,
   клиент делает из него `RemoteError` с кодом соседа, и сервис, который ошибся ключом сервиса или адресом, отвечает своему
   клиенту 401 / 403 / 404 / 400 — будто ошибся клиент. Доказательство: `KotoServerAnswersTests.The_envelope_of_a_refusal_no_endpoint_wrote_is_read_too`
   (сосед на неизвестный маршрут → `RemoteError` с кодом `general.route.not-found`), а `ErrorHttpStatus.Of` даёт этому
   коду 404, `general.request.unauthorized` — 401. Бриф запретил менять `ServiceHttpClient`, поэтому не исправлено. Варианты:
   (а) в `ServiceHttpClient` конверт с кодом из набора ответов не от эндпоинта (`general.request.unauthorized`,
   `general.request.forbidden`, `general.route.not-found`, `general.method.not-allowed`, `general.media-type.unsupported`,
   `general.request.refused`) превращать в ошибку по статусу через `MapErrorResponse` (→ 502, 429 → `RateLimited`) —
   около 10 строк, рекомендую; (б) оставить и описать в скилле: «remote 401/403/404-route mean our own misconfiguration —
   map them in the handler»; (в) не оборачивать 401/403 конвертом (тогда ADR-041 §3.3 не выполняется для аутентификации).
2. **Строгая привязка GET (Н-4) — механизм (81 строка) или запрет/документация.** Сделан механизм, потому что дыра
   реальная (`string Status` в GET доходил `null` до хендлера). Альтернатива по решению 7 «сначала запрет»: удалить
   `RequiredWithoutBody.cs`, оставить в скилле «a GET's query string is not checked — validate it» и показывать в карте
   домена строку `binding` и для запросов. Скажите, если откатить.
3. **Имя `UseKotoExceptionHandler()`** теперь ставит и обработчик статусов. Оставить (как сделано) или переименовать
   в `UseKotoErrorResponses()` одним ломающим изменением.

## Чужие файлы

- `src/Koto.Application/Envelope/Envelope.cs` (владение events-one-road) — только XML-комментарии типа, `Fail` и `ToEnvelope`,
  как велит бриф п. 7: «на HTTP это тело отказа, для типизированных транспортов — полный ответ». Код не менялся.
- `adr/ADR-026-error-model-and-envelope.md` — строка «Ревизован: ADR-041» в шапке и пометка в §3.4.
- `tests/Koto.Testing.Tests/ResultShapesTests.cs` — новый файл к новому `ResultShapes.cs` (проект тестов — владение
  map-testing; существующие файлы не трогал). В сборке тестов появились `ImportRowsCommand` и `GetOrderSummaryQuery` без
  хендлеров — проверки, которые сканируют всю сборку, на них не реагируют (прогон `Koto.Testing.Tests` зелёный).
- `tests/Koto.Infrastructure.Http.Tests/Koto.Infrastructure.Http.Tests.csproj` — добавлен `Microsoft.AspNetCore.TestHost`
  10.0.2 (тесты в моём владении).
- `samples/Shop/Shop.Api/Endpoints/Endpoints.cs` — только комментарий над эндпоинтами (в моём владении), вне `#region snippet`.

## Что удалено

- Из пакетов API ушло построение конверта успеха: `Envelope.Ok` и успешная ветка `ToEnvelope` в библиотеке больше не
  вызываются (остаются в `Koto.Application` как заготовка для SignalR и ответов Kafka, ADR-041 §3.4).
- Код `validation.binding.failed` больше не возникает (`ToError` в `KotoFastEndpointsConfig`).
- Удалены дублирующие тесты `EnvelopeEndpointTests.Command_success_returns_200_envelope` и
  `.Void_command_success_returns_200_envelope_with_null_result` — их заменили тесты §6.1–6.2.

Строки `src` в своём владении (`.cs`, без `obj`/`bin`):

| Каталог | `d049ba7` | после |
|---|---|---|
| `src/Koto.Api.AspNetCore` | 899 | 987 (+58 `KotoStatusCodeResponse.cs`: обёртка и 7 ошибок; +16 словари в `KotoJson`; помощники Minimal/MVC короче) |
| `src/Koto.Api.FastEndpoints` | 536 | 657 (+81 `RequiredWithoutBody.cs`, Н-4; +~30 метаданные ответа и `null`-тело) |
| `src/Koto.Testing/Architecture/ResultShapes.cs` | — | 70 (новый, риск 2) |
| `src/Koto.Application/Envelope/Envelope.cs` | 69 | 69 (только комментарии) |

## После слияния раунда 3: `samples/Shop.Behaviour.Tests` и `Shop.WithoutKoto`

На `fix/review-2026-12` после слияния всех четырёх веток 14 сценариев `Shop_built_with_Koto` падали: помощник `Reply`
читал `result` из конверта и на успешном ответе. Сценарии приведены к ADR-041, обе реализации проверяются одинаково:

- `Reply.Result` — само тело 2xx (на отказе — исключение с телом отказа), `Reply.IsEmpty` — 204 без тела; `Success` и
  `Errors` читаются только у отказа. Отмена заказа — `204` и пустое тело (было `200` и `result: null`).
- Новый сценарий `A_success_is_the_result_itself`: тело `GET /orders/{id}` — сам заказ, без `success` и `result`,
  два одинаковых запроса дают одинаковые байты. `Every_answer_carries_…` переименован в
  `Every_refusal_carries_the_time_and_the_correlation_id_of_the_request` — время и корреляция теперь только у отказа.
- `Shop.WithoutKoto` отвечал по-старому (конверт на успехе) — приведён к ADR-041: `Reply.Ok(result)` → `Results.Ok`,
  `Reply.NoContent()` → 204, `Envelope` только у отказа (сниппеты `plain/envelope`, `plain/endpoint` в README обновлены
  `sync-snippets.py`).
- **GET без `page`.** Сценарий ждал `validation.greater-than-or-equal.failed` для `/orders?pageSize=20` («query string GET не
  проверяется привязкой»). После Н-4 Koto отвечает `general.value.is-required`, `field: page`: `FindOrdersQuery(…, int Page,
  int PageSize)` требует значение типом. Решено по ADR-038/ADR-041 (тип — правило присутствия, одна форма для тела и query):
  верен ответ Koto. `Shop.WithoutKoto` приведён к нему (`int? page` без значения → `ValueIsRequiredException` с полем,
  вместо подстановки 0), добавлен случай `/orders?page=1` → `pageSize` is-required. Правила диапазона остаются валидатору.
- Карта домена `samples/Shop/docs/domain-map.md`, перегенерированная тестом, сверена с кодом (`CountTheOpenOrder`,
  `FreeTheOrderSlot`, `AnnounceTheCancellation`, `Customer.TakeOrder`/`ReleaseOrder`, `CustomerHasTooManyOpenOrders`) и
  закоммичена.

## Решения владельца 2 (2026-12-11): 5, 6, 7, 9

Ветка `fix/rv3-api-answers`, перемотана на `fix/review-2026-12` (`7fe0140`). Решения 1–4 делает events-one-road;
Application/Startup, Marten и консьюмеры не трогались.

### 5. `ServiceHttpClient`: конверт ответа не от эндпоинта — по статусу

Конверт, единственная ошибка которого — код из `ServiceHttpClient.CodesReadByStatus`, обрабатывается через
`MapErrorResponse` по статусу, как раньше ответ без тела (оба `ReadResultAsync`). Набор — коды, которые пишет
`UseKotoErrorResponses()`: `general.request.unauthorized`, `general.request.forbidden`, `general.route.not-found`,
`general.method.not-allowed`, `general.media-type.unsupported`, `general.request.rate-limited`, `general.request.refused`
и `general.server.internal-error` (его пишут и обработчик статусов для 5xx, и обработчик исключений; раньше сосед с 500
доходил до своего клиента как `RemoteError` с кодом `general.*`, то есть 400). `Koto.Infrastructure.Http` не ссылается на
`Koto.Api.AspNetCore`, поэтому коды записаны строками; тест сверяет набор с типами ошибок пакета API.
Тесты: `ServiceHttpClientTests.An_envelope_no_endpoint_wrote_maps_by_its_status` (401, 403, 415 → `upstream-failed`,
429 → `general.remote.rate-limited`; с значением и без), `KotoServerAnswersTests.The_envelope_of_a_refusal_no_endpoint_wrote_is_an_error_by_its_status`
(хост Koto: маршрут → `ResourceNotFound`, 405 и исключение 500 → `UpstreamFailed`),
`.The_codes_read_by_status_are_the_codes_Koto_writes_for_answers_no_endpoint_wrote`.
Наблюдение, не исправлялось: `general.request.malformed` и `general.value.is-required` соседа (этот сервис собрал неверный
запрос) по-прежнему доходят до своего клиента как 400 — это ответы эндпоинта, решение 5 их не покрывает.

### 6. Строгая привязка GET остаётся

`FindOrdersValidator` проверок присутствия не содержал — только пределы `Page >= 1`, `1 <= PageSize <= 100`; они
остались. Исправлен устаревший комментарий над ним («A GET's query string is not checked by binding: a page left out is 0»).
Текст для скилла: в `references/dotnet-service.md:168` убрать «a GET's query string is not checked that way — validate it»,
вместо неё: «a request without a body (a GET) is bound from the route and the query string the same way: a value its type
requires and left out is `general.value.is-required` with its field». В таблице SKILL.md строку «Presence of request values»
дополнить «— in the body, the route and the query string».

### 7. `UseKotoExceptionHandler()` → `UseKotoErrorResponses()`

Переименовано без синонима (`KotoExceptionResponse.cs`, вызов в `UseKotoApi()`, XML-документация, тесты, ADR-041).
Править у интегратора: `src/Koto.Api.AspNetCore/README.md`, `docs/migrations/0.4-to-0.5.md`, `docs/principles/errors-and-results.md`,
`skills/koto/references/error-model.md`, `skills/koto/references/dotnet-service.md` (там старое имя). Для руководства:
```csharp
// before
app.UseKotoExceptionHandler();
// after: the exception handler and the envelope for answers no endpoint wrote (401, 403, 404, 405, 415, 429)
app.UseKotoErrorResponses();
```

### 9. Статус — только по коду

`ErrorHttpStatus.Of(code, fallback)` без `boundToField`; `KotoApiOptions.StatusCodeFor` и `DomainMap` вызывают его так же.
400 — `general.*`, `validation.*`; отказ домена с полем — 422. Записано в ADR-026 §3.5 (ревизия) и в шапке ADR-026.
Тесты: `ErrorHttpStatusTests.A_refusal_of_the_domain_is_422_and_a_request_not_understood_is_400`,
`KotoApiOptionsTests.A_field_does_not_change_the_status_only_the_code_does`, `.Status_for_list_is_status_of_first_error` (422);
ожидания карты в `DomainMapBehaviourTests` (`meetups.title.*`, `meetups.capacity.negative` с полем → 422).
Карта Shop перегенерирована тестом и сверена: `shop.order-line.no-product`, `shop.order-line.quantity-not-positive`,
`shop.email.malformed`, `shop.customer.staff-address` — 422 (поле осталось), вводный абзац больше не говорит о 400 для поля.
Сценарии `Shop.Behaviour.Tests`: невалидный адрес, адрес сотрудника и плохие строки заказа — 422 в обеих реализациях;
`Shop.WithoutKoto` (`ErrorHandlingMiddleware.StatusOf`, сниппет `plain/error-handling` в README обновлён) решает по коду: `general.*`
и `validation.*` — 400, остальное — 422.

Строка для руководства по миграции:
> **Statuses: only the code decides.** A refusal of the domain bound to a field (`ForField`, a value object's error from a
> validator) answers 422, not 400: `shop.email.malformed` with `field: "email"` was 400 and is 422. 400 is left for a
> request that was not understood (`general.*`, `validation.*`). `ErrorHttpStatus.Of(code, boundToField)` is now
> `ErrorHttpStatus.Of(code)`.

Также у интегратора: README `Koto.Api.AspNetCore` и `Koto.Api.FastEndpoints` («field-bound 400»), таблица статусов в
`skills/koto/references/error-model.md` (строка «…or the error is bound to a `field` | 400» → «code starts with `general.`
or `validation.` | 400»; «a field does not change the status»).
