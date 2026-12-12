# Раунд 4, поток api-status: строгая привязка GET, точные коды в классификаторе, пустое тело, успех без конверта

Бриф: `/Users/ivan/source/koto/docs/koto-review-2026-12/fix4-briefs/api-status.md`. Ветка `fix/rv4-api-status` от
`fix/review-2026-12` (`f4ab684`). Решения владельца — `owner-decisions-3.md`, пункты 3b и 3c.

## 1. Решение 3b: Minimal API и MVC — `general.value.is-required` с полем вне тела

Тексты исключений ASP.NET Core не разбираются.

- **Minimal API** (`KotoParameters`, вызывается из `KotoExceptionResponse` на `BadHttpRequestException` со статусом 400).
  Ответ строится по `IParameterBindingMetadata` эндпоинта, включая свойства `[AsParameters]`. Источник значения задают
  атрибуты `IFromHeaderMetadata`, `IFromRouteMetadata` и `IFromQueryMetadata`; без атрибута значение с `HasTryParse`
  берётся из маршрута, если в шаблоне есть параметр с таким именем, иначе из query. Тело, сервисы и форма пропускаются.
  - Не optional и значения в запросе нет — `general.value.is-required` с полем.
  - Значение есть, но `TryParse` или `Enum.TryParse` его не принимает — `general.request.malformed` с полем.
  - Пользователь видит все ошибки сразу, а не первую, на которой упал RDF.
  - Обработчик исключений очищает endpoint и route values, поэтому они берутся из `IExceptionHandlerFeature`.
- **MVC** (`KotoModelState`):
  - На каждый ключ ModelState вне тела — один ответ. Если `AttemptedValue` пуст — `is-required`, иначе `malformed`.
    Двойная ошибка MVC («не того типа» плюс «не передано» на одном ключе) сводится в одну.
  - Новый `KotoBindingMetadata` (`IBindingMetadataProvider`) ставит `IsBindingRequired` параметру значимого типа без
    `?` и без значения по умолчанию, который читается из строки (`TypeConverter.CanConvertFrom(string)`). Без этого MVC
    молча подставлял `0` вместо `[FromQuery] int page`.
- Поле на проводе в camelCase, как всегда в Koto: так пишет `EnvelopeError.ToWireField`. Поэтому заголовок `X-Tenant`
  приходит как `field: "x-Tenant"` (см. «Расхождения»).
- Попутно: `BadHttpRequestException` с другим статусом (413 — тело слишком большое) получает ошибку своего статуса
  (`general.request.refused`, `details.status`), а не `general.request.malformed` с 413 (классификатор дал бы 400).
- Тесты: `StrictQueryBindingTests` (5 сценариев × Minimal / Minimal `[AsParameters]` / MVC / MVC-запись `[FromQuery]`).

## 2. Решение 3c: точные коды и тест-датчик

- В `ErrorHttpStatus` появилась таблица точных кодов, она проверяется первой:
  - `general.method.not-allowed` — 405;
  - `general.media-type.unsupported` — 415;
  - `general.server.internal-error` — 500;
  - `general.server.unavailable` — 503.

  Окончание кода больше ничего не решает: `game.phase.not-allowed`, `connectors.host.not-allowed`,
  `knowledge.document.unsupported` и `shop.server.internal-error` остаются 422 (тест).
- Новая ошибка `ServiceUnavailable` (`general.server.unavailable`) — для 503 без тела. 503 по умолчанию отдаёт
  rate limiter ASP.NET Core (`RejectionStatusCode`), раньше такой ответ уходил как `general.server.internal-error`
  со статусом 503.
- `KotoStatusCodeResponse.ErrorFor(status)` — единая таблица «статус → ошибка». Её используют страницы статусов и
  `BadHttpRequestException`.
- Датчик `LibraryStatusSensorTests` не содержит списка кодов:
  - прогоняет через настоящий хост каждый статус 400–599 без тела, необработанное исключение, `BadHttpRequestException`
    400 и 413, тело `{}` и `{`, DELETE на POST-маршрут; для каждой ошибки в ответе проверяет
    `ErrorHttpStatus.Of(code) == статус ответа`;
  - через рефлексию находит все `Error` пакета `Koto.Api.AspNetCore`. Каждая из них должна встретиться среди
    отправленных, иначе её статус никто не проверяет;
  - через рефлексию по `Koto.Domain`, `Koto.Application` и `Koto.Api.AspNetCore` проверяет, что ни один код
    библиотеки не попадает в 422, то есть в класс отказа домена.

  Проверено вручную: если убрать 405 из таблицы, датчик падает с сообщением «general.method.not-allowed is sent with 405,
  but found 400».
- Исключения датчика, обе описаны в «Развилках»:
  - `general.request.refused`: статус лежит в `details.status`, датчик сверяет его;
  - 5xx без тела, кроме 500 и 503.
- `ServiceHttpClient.CodesReadByStatus` дополнен `general.server.unavailable`. Тест на этот список теперь тоже
  собирает коды рефлексией по пакету (исключён `RequestIsMalformed`: его пишет привязка, то есть эндпоинт).

## 3. review4-core Н4-4: GET с `Content-Type: application/json` без тела (FastEndpoints)

`RequestDeserializer` в `UseStrictBinding` читает пустое тело как `{}`, если тела не ждут:
- метод GET, HEAD, DELETE или OPTIONS;
- или каждое свойство запроса пришло из маршрута или query.

Тело считается пустым, если `Content-Length: 0`, если `CanHaveBody == false` или если chunked-тело пустое (первый байт
читается через `EnableBuffering`, затем позиция возвращается). Дальше строгая привязка работает как обычно: значения из
маршрута и query ослаблены, недостающие дают `is-required` с полем. Пустое тело там, где тело ждут (`POST /ping`),
по-прежнему `general.request.malformed`.

Тесты в `StrictBindingEndpointTests`:
- GET с заголовком и без тела, с длиной 0 и без длины: полный запрос даёт 200, неполный — `is-required` `status`;
- `/reset` и `/things/{id}/archive` с заголовком и без тела дают 204;
- `/ping` с заголовком и без тела по-прежнему 400.

Попутно в README FastEndpoints `→ 200 envelope` исправлено на `→ 204` (ADR-041).

## 4. review4-runtime 3: `ServiceHttpClient` и DTO с `success`/`errors`

Разбирать конверт на 2xx не нужно: после ADR-041 сервис Koto не оборачивает успех в конверт. Теперь успех
десериализуется как `T` всегда, а пустое тело или `null` дают `ResponseEmpty`. `ReadResultAsync` без значения считает
любой успех `Result.Ok`. Конверт читается только у отказа, и то если это не ответ «не от эндпоинта».

Дополнительно требовать `correlationId`/`timestamp` (второй вариант ревью) не стал: это эвристика по форме тела, а
статус говорит то же самое однозначно.

Последствие: клиент preview.10 больше не понимает успех сервиса на preview.9 (там успех был в конверте). Прежняя фраза
README «the client reads both forms» была совместимостью ради совместимости, до 1.0 её не держим. Теперь README прямо
говорит обновлять сервис вместе с вызывающими.

Тесты:
- `A_success_is_the_result_even_when_it_looks_like_an_envelope`: оба тела из `new4/H4`, с значением и без;
- `A_success_with_a_null_result_where_a_value_is_expected_is_a_failure_not_an_exception`;
- 503 `general.server.unavailable` по статусу.

Тесты `Envelope_success_returns_result`, `Envelope_success_without_a_value_is_Ok` и
`Envelope_with_null_result_for_a_non_unit_type_is_a_failure_not_an_exception` удалены: они закрепляли старое
поведение.

## Ломающие изменения

**Minimal API / MVC: a missing route, query or header value names its field.**
```text
// before: GET /orders?page=2 → 400 {"code":"general.request.malformed","field":null}   (Minimal API)
// after:  GET /orders?page=2 → 400 {"code":"general.value.is-required","field":"status"}
//         GET /orders?status=new&page=x → 400 {"code":"general.request.malformed","field":"page"}
```

**MVC: a non-nullable value type without a default is required outside the body.**
```csharp
// before: GET /orders?status=new binds page = 0
public IActionResult Find([FromQuery] string status, [FromQuery] int page) => …
// after: 400 general.value.is-required, field "page". If it may be absent:
public IActionResult Find([FromQuery] string status, [FromQuery] int page = 1) => …   // or int? page
```

**Status of the library's own codes.**
```text
ErrorHttpStatus.Of("general.method.not-allowed")     before 400  after 405
ErrorHttpStatus.Of("general.media-type.unsupported") before 400  after 415
ErrorHttpStatus.Of("general.server.internal-error")  before 400  after 500
bodiless 503 (the rate limiter's default)            before general.server.internal-error  after general.server.unavailable
BadHttpRequestException(413)                         before 413 general.request.malformed  after 413 general.request.refused
```
`KotoApiOptions.Map(...)` rules a service wrote to fix these by hand can go.

**FastEndpoints: an empty JSON body where none is expected.**
```text
// before: GET /orders?page=1&pageSize=5 with Content-Type: application/json, no body → 400 general.request.malformed
// after:  200 (or general.value.is-required with the field the query string leaves out)
```

**`ServiceHttpClient`: a success is the result.**
```csharp
// before: 200 {"success":true,"errors":[],"imported":5} → Result failed: general.response.empty
//         200 {"success":true,"result":{…},"errors":[],…} (a preview.9 service) → the result inside
// after:  200 {"success":true,"errors":[],"imported":5} → ImportReport { Imported = 5 }
//         a preview.9 service's wrapped success is read as T — update the service with its callers
```

## Что поменять в скилле

Строки 90–91 SKILL.md и раздел 4 `error-model.md` («`T` must be sent (body, route, query string)») теперь верны для всех
трёх хостов. Добавлять ничего не нужно. Предлагаемые правки (≈ +25 слов):
- `error-model.md`, рядом с таблицей HTTP-статусов: «The library's own answers have exact codes: 405
  `general.method.not-allowed`, 415 `general.media-type.unsupported`, 500 `general.server.internal-error`, 503
  `general.server.unavailable`; a domain's `*.not-allowed` stays 422.»
- `dotnet-service.md`, «Calling another service», если там описано чтение успеха: «a success is the result itself —
  `ServiceHttpClient` never reads it as an envelope». Сейчас в скилле этого нет, отдельная строка не обязательна.

## Что поменять в руководстве миграции (интегратор)

`docs/migrations/0.4-to-0.5.md`, раздел preview.9 → preview.10:
- таблица около строки 748: добавить `503 (rate limiter default)  general.server.unavailable`, а последнюю строку
  заменить на `another 4xx / 5xx, no body  general.request.refused (details.status) / general.server.internal-error`;
  статусы 405/415/500 теперь даёт и `ErrorHttpStatus.Of`;
- строки 896–900: заменить «`ServiceHttpClient` reads that and the old envelope alike, so services on different previews
  understand each other» на «A success is the result itself; `ServiceHttpClient` never reads a success as an envelope —
  update a service together with its callers», а в список кодов, читаемых по статусу, добавить
  `general.server.unavailable`;
- в «Strict binding» добавить: «Outside the body too — route, query string, header — in Minimal APIs and MVC as in
  FastEndpoints; in MVC a non-nullable value type without a default (`[FromQuery] int page`) is now required: give it a
  default or make it `int?`.»;
- `PackageReleaseNotes` (`src/Directory.Build.props`): «Strict binding outside the body in Minimal APIs and MVC; the
  library's own answers are classified by exact code (405/415/500/503); `ServiceHttpClient` reads a success as the
  result.»

## Развилки для владельца

1. **5xx без тела, кроме 500 и 503** (501, 502, 504…, их выставил сам эндпоинт). Сейчас уходит
   `general.server.internal-error` со статусом эндпоинта, а классификатор даёт 500. Датчик это исключение пропускает
   явно. Варианты:
   - (а) так и оставить: редкий случай, статус выбрал сам сервис;
   - (б) `RequestRefused` на любой другой статус, тогда код `general.request.refused` при 5xx;
   - (в) новый `general.server.failed` со статусом в `details.status`, как у `refused`.

   Рекомендую (в): статус понятен, тип ошибки один на класс.
2. **`general.request.refused`** по-прежнему несёт переменный статус (406, 408, 413…), а классификатор даёт ему 400.
   Варианты:
   - (а) так и оставить: статус в `details.status`, датчик сверяет его;
   - (б) завести точные коды для частых статусов (413 `general.request.too-large`, 408 `general.request.timeout`).

   Рекомендую (а).
3. **`general.response.empty`** (`ServiceHttpClient`, удалённый сервис ответил 2xx без результата) классифицируется
   как 400 (`general.*`): «запрос не понят». По смыслу это сбой зависимости, 502. Это не ответ «сам по себе», поэтому
   датчик его не ловит. Варианты:
   - (а) точный код → 502;
   - (б) переименовать в `general.remote.upstream-failed` с причиной в `details`;
   - (в) оставить.

   То же касается `general.remote.unknown-error`: удалённый сервис прислал код вне формата, а клиент получает 400.

## Расхождения

- Поле заголовка приходит в camelCase (`x-Tenant`): `EnvelopeError.ToWireField` переводит каждое поле в camelCase.
  Для полей тела, маршрута и query это нужно, для имени заголовка выглядит странно. Файл в `Koto.Application`, не в моём
  владении. Если править, то так: не трогать сегмент с `-`.
- Ошибки валидаторов FastEndpoints (`Validator<T>`) уходят с 400 даже тогда, когда в `CustomState` лежит доменная ошибка
  с классом 422. В Koto валидация идёт через `ValidationBehavior`, валидаторы FE она не подключает, поэтому это не код
  библиотеки и в датчик не входит. Отмечаю для полноты.

## Чужие файлы

`src/Koto.Application/Errors/ErrorHttpStatus.cs` и `tests/Koto.Application.Tests/ErrorHttpStatusTests.cs`
(классификатор выделен потоку брифом: «`ErrorHttpStatus` в `src/Koto.Domain`», фактически он в `Koto.Application`).
Других чужих файлов нет.

## Что удалено / объём

- `src`: +321 / −84 (13 файлов, вместе с README).
- Из `ServiceHttpClient` удалён разбор конверта на успехе.
- Из `KotoStatusCodeResponse` убран `switch`, вместо него `ErrorFor`.
- В README `Koto.Api.AspNetCore` снята оговорка «a missing query value there is `general.request.malformed`».
- `tests`: +439 / −37, три теста старого поведения `ServiceHttpClient` удалены.

## Проверки

- `dotnet build Koto.slnx --no-incremental`: 0 предупреждений, 0 ошибок.
- `dotnet test Koto.slnx`: 1137 тестов, 0 упавших, 1 пропущен (было 1099), на Postgres (Testcontainers).
- `python3 scripts/sync-snippets.py --check`: ok.
- `python3 scripts/check-skill-names.py`: 347 ссылок, все известны.
