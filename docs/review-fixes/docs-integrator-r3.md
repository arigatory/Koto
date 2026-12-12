# Поток docs-integrator, раунд 3: документация 0.5.0-preview.10 после третьего ревью

Ветка `fix/review-2026-12` (worktree `rv-integration`), поверх слияния четырёх потоков раунда 3 (`c134a4e`). Задание:
`/Users/ivan/source/koto/docs/koto-review-2026-12/fix3-briefs/docs-integrator.md`; решения владельца — `common.md` и
`owner-decisions-2.md` там же, плюс дополнение владельца по ходу работы (служебные таблицы библиотеки). Версия остаётся
`0.5.0-preview.10`: раздел гайда и README описывают переход preview.9 → итоговый preview.10.

## Что сделано

| Пункт задания | Результат |
|---|---|
| 1. Гайд миграции | `docs/migrations/0.4-to-0.5.md`, раздел preview.9 → preview.10. **Убрано то, что раунд 3 отменил:** очередь доменных событий, `DomainEventHandler<TEvent>` (`Then`/`IfRefused`), `DomainEventTranslator<,>`, `DomainEventJson` и абзац «VO переживают очередь», скрейпер Koto под `AutoApplyTransactions()`, присоединение команды к транзакции Wolverine, `WithoutTransactions()`, `IUnitOfWork.CurrentTransaction`, `TransactionOf`, отметка в транзакции Wolverine, `DomainEvents.ShouldSurviveTheQueue`, `UseKotoExceptionHandler()`, `Of(code, boundToField)`, «GET не проверяется привязкой», успех в конверте (и в нумерованных разделах 0.4 → 0.5: §4, §5, §7, §8, «At a glance», чек-лист 5, 8, 9). **Добавлено:** вводная о третьем ревью; «Not caught by the compiler» 12 → 18 пунктов, **отдельной строкой п. 14 «Statuses: only the code decides»** (отказ домена с полем — 422, а не 400; ревизия ADR-026 §3.5) и та же таблица до/после в разделе API; раздел «Events: domain events in the command, integration events with the commit» с примерами до/после: **обработчик доменного события**, транслятор → обработчик с публикацией, `[NotPublished]` → `[NoHandler]` (наследование), **хендлер Wolverine с логикой → команда**; **консьюмер → команда** (`ToCommand`, `IsTooEarly`) в Messaging; **клиент HTTP**: успех без конверта, 204, fetch-помощник до/после, базовые эндпоинты, Minimal/MVC, ответы не от эндпоинта, `UseKotoErrorResponses()`; вложенные команды до/после и `slowTransaction` в Concurrency; KOTO005–008 до/после; Marten — схема вне Development (оба пути) и **фраза владельца про служебные таблицы и право создавать таблицы**; `ServiceHttpClient` и коды ответа не от эндпоинта; Tests — `ResultShapes`, `InMemoryRepository.Where`, implicit using, новая карта; рукописная единица работы в §7 переписана под `DomainEventDispatcher.DispatchAsync`. «Removed API» +9 строк, «Compile errors» +12 строк, чек-лист 11–20 переписан |
| 2. Скилл | **8 118 → 8 115 слов** (`wc -w skills/koto/SKILL.md skills/koto/references/*.md`). `SKILL.md`: таблица механизмов (+KOTO006, KOTO007/008, `IDomainEventHandler`/`[NoHandler]`, «хендлер Wolverine без хранилища», присутствие в body/route/query и значения словаря, `null`-тело; убраны `WithoutTransactions()`, скрейпинг, «обработчик коммитит», «события переживают очередь»), конвенции 10 (одна транзакция, обработчик доменного события, вызывающий собирает последовательность команд), 11 (валидатор — для того, что не доходит до домена), 12 (**строка про пул с цифрами ревью**: 6 из 12 команд на пуле 3, `koto.transaction.duration`, 500 мс), 13 (одна дорога), 15 (клиент: 2xx — результат, 204, конверт только на 4xx/5xx; статус только по коду). `domain-as-spec.md`: **рецепт «правило на два агрегата» — сниппет `koto/domain-event-handler`** (`CountTheOpenOrder`) и текст ADR-040; публикация — обработчик (`AnnounceTheCancellation`); `[NoHandler]` с наследованием; сущность внутри агрегата; `details` — примитивы; «поле не меняет статус»; часы — сниппет `koto/test-clock`; строка `using Koto.Testing.Assertions` удалена; восемь тестов (−`ShouldSurviveTheQueue`, +`ResultShapes`); карта. `dotnet-service.md`: **валидатор — сниппет `koto/validator` (`FindOrdersValidator`) с текстом из `r3-map-testing.md`**; **оговорка «GET-запросы не проверяются строгой привязкой» убрана** (решение 6), вместо неё «запрос без тела привязывается из маршрута и query string так же»; таблица событий (`IDomainEventHandler`, хендлер Wolverine отправляет команду), консьюмер с `ToCommand`/`IsTooEarly`, Marten — схема вне Development, служебные таблицы; `UseKotoErrorResponses()`; EF без outbox и своя единица работы; чтение через соединение команды; `ServiceHttpClient` — обе формы успеха и коды по статусу; таблица пакетов сокращена (типы — в таблице пространств имён). `error-model.md`: §5 — успех без конверта, 204, ответы не от эндпоинта, `ResultShapes`, строка статусов 400 без «или поле»; §6 — ветвление по статусу и fetch-помощник; §4 — строка `MustBePresent` убрана; миграция свёрнута в пять пунктов «чего не скажут компилятор и старт» |
| 3. ADR | Статусы в одном формате «✅ Принято · **Ревизовано …**»: ADR-026 (ADR-041 §3.4, решение владельца §3.5), ADR-029, ADR-031 (ADR-037, ADR-042), ADR-032 (ADR-037, ADR-041 §5), ADR-034 (`WithoutTransactions()` удалён; пометка в таблице), ADR-035 (ADR-042), ADR-038 («Дополнено»: GET, `null`-тело, словари), ADR-039 (`boundToField` удалён; пометка в §2.3). ADR-036 — «❌ Заменён ADR-040» (без изменений). ADR-040 и ADR-041 — просто «✅ Принято», ссылка на поток вынесена в строку «Реализация». ADR-030, 037, 042, 043 уже были согласованы |
| 4. Прочее | `PLAN.md`: вводная (третье ревью, ADR-029…043), пометки в п. 1, 2, 7, 8, 9 («заменён п. 12»), 10; новые п. 12–16. `PackageReleaseNotes` переписан (одна дорога, синхронные события, успех без конверта, статус по коду, KOTO003–008, схема Marten). `CLAUDE.md`: статус, стартовые проверки, конкуренция (пул, KOTO007/008), «вложенных команд нет», анализаторы с ADR-043, успех без конверта, статус только по коду, привязка, раздел «События» заново (одна дорога, синхронные события, консьюмер). README: `Koto.Api.FastEndpoints` (таблица эндпоинтов, ответы, GET, статусы, Upgrading), `Koto.Api.AspNetCore` (ответы, `UseKotoErrorResponses()` и коды, Minimal/MVC, статусы, Upgrading), `Koto.Infrastructure.Http` (успех без конверта, коды по статусу), `Koto.EventSourcing.Marten` (служебные таблицы), `Koto.Application` (конверт, Upgrading), `Koto.Validation` (`MustBePresent` — для запросов не из HTTP), корневой `README.md` (абзац перед валидатором), `<Description>` двух пакетов API. `docs/principles`: `architecture.md` (поток данных), `ddd.md` (события, правило на два агрегата), `errors-and-results.md` (успех, статусы, гарантии, исключения) |
| 5. Проверка | см. ниже |

**Правка эталона:** в `samples/Shop/Shop.Tests/ArchitectureTests.cs` (регион `behaviour-checks`) добавлен тест
`No_result_looks_like_the_envelope` (`ResultShapes.ShouldNotLookLikeTheEnvelope`): скилл говорит «восемь однострочных
тестов», и теперь их столько же в эталоне (мелочь Н-6 «восемь против семи»). Сниппет разошёлся в README Koto.Testing.

## Проверка

- `python3 scripts/sync-snippets.py` — «updated: nothing» (после правок); `--check` — «out of date: nothing».
- `dotnet build Koto.slnx --no-incremental` — 49 проектов, 0 предупреждений, 0 ошибок.
- `samples/Shop/Shop.Tests` 46/46, `samples/Shop.Behaviour.Tests` 55/55, `tests/Koto.Testing.Tests` 153 + 1 пропущенный
  (прежний намеренный).
- Якоря внутри гайда проверены скриптом: битых ссылок нет.
- Скилл: `wc -w skills/koto/SKILL.md skills/koto/references/*.md` — **8 115** (было 8 118).

## review3-core Н-6

1. Валидатор-дубль привязки — закрыто: сниппет теперь `FindOrdersValidator` (только пределы `Page`/`PageSize`), текст
   скилла и README — «валидатор для того, что не доходит до домена»; `MustBePresent()` из примеров убран.
2. `phone?.Value` и KOTO005 — закрыто кодом (sensors), сниппет скилла не менялся, KOTO005 в таблице скилла перечисляет `?.`.
3. «`validation.binding.failed` заменён» — теперь верно для всех хостов (api-answers Н-3: кода нет нигде в `src`).
4. «Восемь тестов, в эталоне семь» — закрыто (см. «Правка эталона»).

## Расхождения

1. **ADR-044 нет.** Задание называет ADR-040…044; поток map-testing его не завёл (карта реализует ADR-040 §3.7).
   Последний ADR — 043.
2. **`koto.consumed_messages` создаётся при первом обращении, а не на старте** (`PostgresProcessedMessageStore.EnsureSchemaAsync`),
   и не создаётся вовсе при `AutoCreateSchema = false`. Фраза владельца («создаются сами на старте») записана точно:
   «Wolverine's on start, `koto.consumed_messages` on first use». Таблицы Wolverine создаются на старте в любом окружении
   (r3-events-one-road, решение 4).
3. **Строгая привязка GET — только FastEndpoints.** Minimal API отвечает на пропущенный query-параметр
   `general.request.malformed` без поля, MVC — `malformed` с полем (r3-api-answers, расхождение 4). Так и написано в
   README Api.AspNetCore и гайде; скилл говорит «same way» в разделе FastEndpoints-эндпоинтов.
4. **`ResultShapes` проверяет только пару `Success` + `Errors`**, а не «результат — объект, не массив и не примитив»
   (так формулировал r3-api-answers для скилла). В скилл и README попала только проверяемая часть.
5. **Коды 405/415 в классификаторе** (`general.*` → 400) и в обёртке статусов (свой статус ASP.NET Core) расходятся
   (r3-api-answers, расхождение 3); видно только тому, кто сам вернёт эти ошибки из хендлера. Не правилось.
6. Наследие: тексты принятых и заменённых ADR (036, 030 §6, 037) и ранних разделов гайда (preview.1…9 обёртывали успех)
   оставлены как история; старые сигнатуры в планах фаз `docs/packages/*` не правились (как и в раунде 2).
7. `skill-version` оставлен `0.6.0`: скилл не публиковался вместе с пакетами. Лендинг `koto-web` не синхронизирован
   (деплой по команде).

## Развилки для владельца

1. **`FakeRepository<TAgg, TId>` — второй способ** того же, что `InMemoryRepository` над `new InMemoryUnitOfWork()`
   (предложение r3-map-testing). С запросами в `IOrderRepository` фейк требует ручной реализации каждого запроса (в эталоне
   `CancelOrderTests` — `FindAsync` бросает `NotSupportedException`). Варианты: (а) удалить `FakeRepository`, тесты
   хендлеров — на `InMemoryRepository` (−38 строк `src`, правка эталона и скилла); (б) оставить. Скилл пока показывает
   `FakeRepository` с комментарием «the interface's own queries».
2. **Привязка GET в Minimal API и MVC** (расхождение 3): сводить ли к `general.value.is-required` с полем, как в
   FastEndpoints (разбор текстов ASP.NET Core — новый механизм), или оставить и описать (сделано).
3. **405/415 и классификатор** (расхождение 5): (а) оставить; (б) правило в `ErrorHttpStatus` для этих двух кодов.

## Не сделано

- Тег и публикация (по заданию). Перед тегом — полный `dotnet test Koto.slnx` и Release `dotnet pack`
  (`skills/koto/references/publishing.md`); в этом потоке прогонялись только Shop, Shop.Behaviour и Koto.Testing.
- Клиенты вне репозитория (`rbg` `mobile/src/api/client.ts`, `backend/tests/Shared/EnvelopeHttpExtensions.cs`,
  `ai-ai-ai` `Repro.Api/Access.cs`) нужно поправить вместе с переходом на preview.10 (список — r3-api-answers).
