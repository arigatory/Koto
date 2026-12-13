# Koto — .NET DDD/Microservices Library Suite

Open-source набор NuGet-пакетов для DDD, CQRS, Event Sourcing и Kafka в .NET микросервисах.
Референс-потребитель: **agent-server** (`/Users/ivan/source/koto/repos/sk-agent-demo/koto-agent/apps/agent-server`) — реальный wiring всех слоёв (Domain/Application/Validation/EFCore/FastEndpoints/Observability) через PackageReference.

## Текущий статус
- Все **14 пакетов** опубликованы на nuget.org (профиль `arigatory`); стабильная `0.4.0`, актуальная
  предварительная — `0.5.0-preview.12` от 2026-12-13 (preview.11 и два дополнения: модели чтения в транзакции команды,
  ADR-045, и условный GET, ADR-046; preview.11 — это preview.10 и одно исправление: `LockAsync` ждёт блокировку две
  секунды в сумме): всё из preview.9 (модель ошибок и конверт ADR-026, ADR-027/028)
  и исправления по пяти ревью 2026-12 (ADR-029…044 и их ревизии): конкуренция и повтор команды в том же scope под
  транзакцией на время хендлера (5 попыток, `LockAsync` для двух горячих агрегатов); одна дорога (коммитит только
  `TransactionBehavior`, хендлеры Wolverine и консьюмеры отправляют команду, вложенных команд нет, на сообщение
  консьюмера одна команда и один коммит, сохранение хранилища в хендлере Wolverine вне команды — исключение); дорога для
  саг (намерение → сообщение как быстрый путь → задача по состоянию как гарантия; три вида эффекта; `samples/Bonus`,
  приёмка под сбоями — `samples/Bonus/load/`) и один рецепт перевода; шаги эндпоинта `CheckAsync`/`AfterAsync` и исход
  команды с `Answer` (`KOTO009`/`KOTO010`, `NoBody`); доменные события синхронные, в транзакции команды; идемпотентность
  (потребитель, событие) с отметкой в транзакции команды; HTTP-успех без конверта, статус только по коду; HTTP-повторы
  только с ключом; анализаторы `KOTO003`–`KOTO010`; строгая привязка и стартовые проверки (событие без маршрута,
  обработчик события с наследниками, запрос с `IUnitOfWork` — ошибка старта); домен без часов; хранилище в памяти
  Koto.Testing как база (`FakeRepository` удалён).
- **Главный критерий:** код домена читается как спецификация, примеры понятны новичку, сложность берёт на себя
  библиотека. Эталон — `samples/Shop` (компилируется и тестируется в CI); рядом `samples/Shop.WithoutKoto` —
  тот же сервис без Koto. Сниппеты README и скилла копируются из примера: `python3 scripts/sync-snippets.py`
  (CI запускает с `--check`). Меняешь счастливый путь — сначала меняй пример.
- Релиз: bump `<Version>` в `src/Directory.Build.props` → push `main` → зелёный CI на `main` → тег `vX.Y.Z` → push тега →
  CI `publish.yml` пакует (версия из тега) и пушит все пакеты на nuget.org через Trusted Publishing (OIDC + `NuGet/login`,
  политика на nuget.org для `arigatory/Koto` + `publish.yml`, глоб `Koto.*`; API-ключей с истекающим сроком нет) →
  проверка версии на nuget.org.
- **Ничего лишнего:** до 1.0 совместимость не держим — никаких синонимов, `[Obsolete]`-заглушек и форвардеров.
  Устаревшее удаляется в том же изменении; второй способ сделать то же самое — повод удалить один из них.
- Breaking changes: руководство для потребителей `docs/migrations/<from>-to-<to>.md` (англ., код до/после), на него ссылаются
  README затронутых пакетов («Upgrading from …») и `PackageReleaseNotes` в `src/Directory.Build.props`; `PLAN.md` — русская история релизов.
- Шаблоны (`Koto.Templates`, Phase 5) — НЕ начаты; новые сервисы скаффолдятся вручную по `samples/Shop`.
- Лендинг с документацией — отдельный репозиторий (`/Users/ivan/source/koto/repos/koto-web`), страницы пакетов там —
  копии `src/*/README.md`.
- Детальный индекс фаз: `PLAN.md`
- Планы пакетов: `docs/packages/`
- ADR: `adr/ADR-NNN-<slug>.md` по шаблону `ADR_.md`, на русском. Скиллы `domain-modeling` / `grill-with-docs`
  по умолчанию пишут в `docs/adr/0001-….md` — здесь использовать `adr/` и нумерацию `ADR-NNN`.
- Скилл для агентов-потребителей: `skills/koto/` (источник правды, публикуется с репо; `~/.claude/skills/koto` у автора — симлинк на него).
  Меняется вместе с публичным API и README: конвенции, чеклист миграции, `koto-version` во frontmatter.

## Тесты: быстрый цикл и полный набор
- Во время работы — быстрые тесты затронутых пакетов: `scripts/test-fast.sh` (проекты, которые задевают незакоммиченные
  правки; `scripts/test-fast.sh main` — плюс коммиты ветки, `--all` — все быстрые, ~10 с). Это всё, кроме тестов с
  `[Trait("Category", "Integration")]` (Docker: Postgres, Kafka).
- Контейнер не стартовал после 4 попыток — в сборке падает один тест с причиной, остальные Docker-тесты пропущены
  (`tests/Shared/DockerTestFramework.cs`). Новая тестовая сборка с контейнером подключает `ContainerStart.cs`,
  `DockerTestFramework.cs` и атрибут `Xunit.TestFramework`, как соседние `.csproj`.
- Перед коммитом — полный набор: `scripts/test-all.sh` (= `dotnet test Koto.slnx`, как в CI, ~35 с).
- Новый тестовый класс с контейнером — с трейтом `Integration`, иначе быстрый прогон падает с подсказкой (`tests/Shared/TestDocker.cs`).
  Postgres — `TestPostgres.CreateDatabaseAsync()`: один контейнер на сборку, своя база на тест; контейнер на класс не заводить.

## Стек (все MIT/Apache 2.0)
- Messaging: **Wolverine** + WolverineFx.Kafka
- Event Sourcing: **Marten** (PostgreSQL)
- ORM: **EF Core 10**
- API: **FastEndpoints** + **Koto.Api.AspNetCore** (`AppResult<T>` → результат или `Envelope<T>` отказа: Minimal API, MVC, FastEndpoints)
- Observability: Serilog + OpenTelemetry .NET
- Validation: FluentValidation **v12** (диапазон `[12.0.0,13.0.0)`, Apache 2.0)
- Testing: xUnit + NSubstitute + AwesomeAssertions + Testcontainers.NET

## Принципы (подробнее в docs/principles/)

### DDD
- Агрегат — единственная точка изменения состояния. Никаких прямых изменений через репозиторий.
- `AggregateRoot<TId>` хранит uncommitted domain events; диспатч через Wolverine outbox.
  `EventSourcedAggregateRoot<TId>` тоже в `Koto.Domain` — домен никогда не ссылается на Marten.
- Домен ссылается только на `Koto.Domain`: проверяется тестом `Layers.DomainShouldBePure(assembly)` (`Koto.Testing`).
- Value Object = `record` (простые) или `ValueObject` abstract base (кастомная equality).
- Валидация живёт в фабричных методах: `Email.Create(string) → Result<Email>`. Фабрика — это разбор: она
  отвечает, является ли строка почтой, и **никогда не возвращает «обязательно»** (`EmailIsRequired` — ошибка в
  понимании). Нужно ли значение, решает тот, кому оно нужно: агрегат — ненулевым параметром, запрос — типом
  (`string` обязателен, `string?` нет; строгая привязка). Значение, нужное хендлеру, хендлер разбирает сам один раз и
  привязывает отказ `ForField`; валидатор — для того, что нужно только запросу (`MustBePresent`,
  `MustBeValueObjectOrNull(Phone.Create)`, `Must(…).WithErrorCode(…)`). Необязательность нигде не спрятана.
- Репозиторий: `Add`/`Delete` — синхронные (change tracker), `GetByIdAsync` — async. Коммит = зона UoW.
- Интерфейсы `IRepository` и `IEventSourcedRepository` живут в **Koto.Application** (не в Domain и не в инфраструктуре), рядом с `IUnitOfWork`:
  порт принадлежит слою потребителя (хендлерам); домен — только сущности/VO/события/Result.
- Pipeline behaviors — opt-in через `KotoApplicationOptions`:
  `AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), asm)` + `AddKotoValidation(asm)`.
  Порядок в цепочке опций = порядок исполнения (Logging → Validation → Transaction, проверяется при старте по всем вызовам). Одна дорога валидации:
  behavior ставит только `AddValidationBehavior()`, `AddKotoValidation` лишь регистрирует валидаторы (без behavior — ошибка старта).
  Behaviors регистрируются как open generic и закрываются по **конкретному** типу команды/запроса.
  Стартовые проверки (`IKotoStartupCheck`, `Koto.Application/Startup`; вне generic host — `provider.ValidateKoto()`): у
  команды/запроса ровно один хендлер, результат не nullable, зависимости хендлеров и behaviors есть (по конструкторам, без создания), `IUnitOfWork` без
  `AddTransactionBehavior()` — ошибка, валидатор только на команду/запрос, у доменного события есть обработчик своего
  типа или `[NoHandler]` (обработчик базового события — ошибка), у интеграционного события есть консьюмер в сервисе или
  топик, хендлер Wolverine не берёт хранилище ни в одном методе и middleware.
- Конкуренция (ADR-029, ADR-035): у каждого агрегата токен (`xmin` / `Version`), транзакция БД держится всё время
  хендлера; при конфликте (и `55P03`) `TransactionBehavior` откатывает всё (трекер, outbox, очередь интеграционных
  событий, сырой SQL) и повторяет команду в том же scope (`AddTransactionBehavior(maxAttempts: 5, slowTransaction)`),
  затем отвечает `general.aggregate.conflict` (409). Два агрегата, которые одновременно меняют другие команды, —
  `repository.LockAsync([a, b], ct)` первой строкой хендлера (блокировка в порядке id, PostgreSQL/Marten/память). Хендлер
  может выполниться несколько раз — внешние вызовы идемпотентны; транзакция держит соединение пула, поэтому внешний
  вызов — до или после команды (`KOTO007`), чтение — через соединение команды (`KOTO008`); долгие транзакции видны в
  `koto.transaction.duration`, а исходящий HTTP в транзакции — в Warning 1110 и `koto.transaction.http_calls`
  (Koto.Observability, любой клиент `IHttpClientFactory`); 1102 называет число таких вызовов попытки. Коммитит только
  `TransactionBehavior`: `IUnitOfWork.CommitAsync` из хендлера — исключение; команда, которая ничего не пишет, — запрос.
  Конфликт EF и Marten приходит как BCL `System.Data.DBConcurrencyException`.
- Вложенных команд нет (ADR-042): команда и обработчик доменного события не отправляют команд (`KOTO006`,
  `NestedCommandException`). Составление — через доменные события; последовательность команд собирает вызывающий
  (эндпоинт, задача, консьюмер), каждая своей транзакцией.

### Result, Error, AppResult, Envelope (v0.5, ADR-026, ADR-027)
- Три слоя: домен возвращает `Result` / `Result<T>` (ошибки `Error`), хендлеры — `AppResult` / `AppResult<T>`
  (ошибки `EnrichedError`), API отдаёт успех как есть, а отказ — `Envelope<T>` `{ success, result, errors[{code,message,field,details}], correlationId, timestamp }`.
- Операция без значения — `Result`, заканчивается `return Result.Ok;`. Типа `Unit` нет.
- Доменный исход входит в `AppResult` неявно: `return new OrderNotFound(id);`, `return x.Errors;`,
  `return order.Cancel(reason, now);`. `ForField("email")` / `Enrich<MeetupFull>(full => …)` — только когда хендлеру есть что добавить.
- `Error` **абстрактный**: каждая ошибка — record из каталога (`sealed record OtpExpired(DateTimeOffset At) : Error("identity.otp.expired", "…")`),
  свойства record = гарантированные `details`. Код ≥3 kebab-case сегментов, валидируется при компиляции (`KOTO003`,
  `KOTO004` — «не найдено» без `.not-found`) и при создании. Общие: `new Errors.General.ValueIsRequired()`,
  `InvalidLength(min, max)`; общего «не найдено» нет — только типизированные `*.not-found` (`OrderNotFound`).
- Проброс всех ошибок: `return x.Errors;` (`ErrorList` неявно → результат). Первая ошибка — `FirstError`
  (заголовок, статус), пробрасывать её нельзя — ошибка компиляции `KOTO002`.
- `Result.Combine(...)`, `Result.Sequence/Traverse` собирают все ошибки.
- Результат нельзя отбрасывать: `order.Cancel(...);` отдельной строкой — ошибка компиляции `KOTO001`
  (намеренный сброс: `_ = …`); `.Value` без проверки — `KOTO005`; вложенная команда — `KOTO006`, HTTP и второе
  соединение в транзакции команды — предупреждения `KOTO007`/`KOTO008`; `Answer` эндпоинта называет каждый исход —
  `KOTO009`, исход не уходит телом — `KOTO010`. Анализаторы (`src/Koto.Analyzers`, ADR-028, ADR-033, ADR-043)
  едут внутри пакета `Koto.Domain` и проверяют сам репозиторий.
- Время в домен приходит параметром `DateTimeOffset now`; хендлер берёт его из `TimeProvider`. `DomainEvent` часов не читает
  и `OccurredAt` не имеет (момент — поле события из `now`); `IntegrationEvent.OccurredAt` обязателен, его задаёт производитель.
  Проверка — `Layers.DomainShouldNotReadTheClock`.
- На HTTP успех — сам результат (200) или 204 без тела, конверт — только у отказа (ADR-041); ответы не от эндпоинта
  (401/403/404/405/415/429/500/503) — тоже конверт (`UseKotoErrorResponses()`). Шаги границы HTTP — `CheckAsync` (до
  команды, отказ — ответ) и `AfterAsync` (после фиксации) у всех форм команды; конец, который сохраняется и всё же отказ
  клиенту, — успех с исходом (`Outcome`), эндпоинт `CommandEndpoint<TCommand, TOutcome, TResult>` отвечает `Answer`.
- HTTP-статус — грубый класс только по коду, поле его не меняет (`*.not-found` 404, `*.already-*`/`*.conflict` 409,
  `*.rate-limited` 429, `*.upstream-unavailable`/`-timeout`/`-failed` 503/504/502, `general.*`/`validation.*` 400 — запрос
  не понят, иначе 422, в том числе отказ домена с полем; коды самой библиотеки — по всему коду: 405, 415, 500, 503,
  `general.response.empty`/`general.remote.unknown-error` 502), при нескольких
  ошибках решает первая; `KotoApiOptions.Map<TException>(e => error)` для исключений, на которые клиент может
  отреагировать. Остальные исключения — 500. Классификатор один — `ErrorHttpStatus` (API и карта домена). Привязка
  запроса строгая: ненулевое поле в теле, маршруте и query string (и `null` в `List<string>` и значениях словаря, ненулевое
  `init`-свойство) без значения — 400 с `field`,
  `T?` необязателен; нечитаемое тело — `general.request.malformed`.
- Нет `Maybe<T>` — используем C# nullable (`T?`, `??`, `?.`). Нет `ErrorType` enum — смысл несёт код.

### Модели чтения и условный GET (ADR-045, ADR-046)
- Модель чтения — готовый ответ запроса, строка на ключ. Обработчик доменного события просит обновить ключ
  (`IReadModels.Refresh<TProjection, TKey>(key)`), коммит один раз исполняет проекцию (`IReadModelProjection<TKey>`)
  со всеми ключами после последнего круга событий, в транзакции команды. Логика в `DomainEventDispatcher`; единицы
  работы Koto перед проекциями блокируют ключи (`DispatchAsync(save, lockReadModels, ct)`), чтобы две команды над одним
  ключом не оставили устаревшую строку. Проекция не меняет агрегаты и не просит обновлений (исключение).
- GET-ответ запроса несёт слабый `ETag` от тела и `Cache-Control: private, no-cache`; на `If-None-Match` с тем же
  тегом — `304`. Общая часть в Koto.Api.AspNetCore (`ConditionalGet`: тело собирается там, где пишется, в конвейер
  ничего ставить не нужно), выключатели `[NoConditionalGet]` и `KotoApiOptions.ConditionalGet`.

### События
- `IDomainEvent` — внутренний, меняется свободно, никогда не выходит за пределы сервиса.
- `IIntegrationEvent` — внешний контракт, требует версионирования, публикуется в Kafka.
- `IIntegrationCommand` — команда другому сервису (fire-and-forget через Kafka).
- `IIntegrationCommand<TResult>` — команда с ответом (HTTP или Kafka request/reply).
- Правило: префикс `Integration` = пересекает границу сервиса.
- Одна дорога (ADR-042): коммитит только единица работы Koto. Хендлеры Wolverine и консьюмеры отправляют команду через
  `ICqrsDispatcher` и хранилище не трогают (стартовая проверка); `AutoApplyTransactions`/`[Transactional]` не нужны.
- Датчик в точке записи: сохранение `KotoDbContext` или сессии Marten в потоке хендлера Wolverine вне транзакции
  команды — исключение, ничего не записано (`WolverineHandlerFlow`, Koto.Application). Стартовая проверка — ранняя
  подсказка: читает регистрации по типу, ключевые и `IEnumerable<>`/`Lazy<>`/`Func<>`, фабрику не видит.
- Доменные события синхронные (ADR-040, заменил ADR-036): `IDomainEventHandler<TEvent>` исполняется в транзакции команды
  (кругами, до десяти), отказ обработчика — отказ команды; правило на два агрегата — такой обработчик. В outbox идут
  только интеграционные события: их публикует обработчик доменного события, они уходят с коммитом; у каждого есть
  консьюмер в сервисе или топик (иначе ошибка старта и исключение коммита). Событие без
  обработчика — ошибка старта или `[NoHandler]` (наследуется).
- Потребитель обрабатывает событие один раз на пару (класс потребителя, `EventId`) — `IntegrationEventConsumerBase<T>.ToCommandAsync`
  (внешний вызов — до команды, коммит внутри — исключение);
  отметка пишется в транзакции команды (EF и Marten), отказ — ответ, конфликт и `IsTooEarly` — повтор; корреляция —
  только заголовком (ADR-037).

### Архитектура
- Поддерживаются Clean Architecture и Vertical Slice Architecture.
- `Koto.*` пакеты не диктуют структуру папок — только building blocks.
- `Koto.Application` — только интерфейсы, без зависимостей на инфраструктуру.

### Лицензионные ловушки (не использовать)
- MediatR v13+ → коммерческий (v12 = MIT, можно пинить)
- MassTransit v9+ → коммерческий (v8 = Apache 2.0)
- FluentAssertions v8+ → коммерческий (Xceed) → заменён на **AwesomeAssertions**
- EventStoreDB v24.10+ → ESLv2, использовать **Marten**

> ⚠️ **FluentValidation — НЕ ловушка.** Apache 2.0 на всех версиях (включая v12).
> Используется v12 в диапазоне `[12.0.0,13.0.0)` (см. ревизию ADR-009). Не путать с
> **FluentAssertions**, которая действительно ушла в коммерцию в v8.
