# Koto — .NET DDD/Microservices Library Suite

Open-source набор NuGet-пакетов для DDD, CQRS, Event Sourcing и Kafka в .NET микросервисах.
Референс-потребитель: **agent-server** (`/Users/ivan/source/sk-agent-demo/koto-agent/apps/agent-server`) — реальный wiring всех слоёв (Domain/Application/Validation/EFCore/FastEndpoints/Observability) через PackageReference.

## Текущий статус
- Все **14 пакетов** опубликованы на nuget.org (профиль `arigatory`); стабильная `0.4.0`, актуальная
  предварительная — `0.5.0-preview.9` от 2026-11-30 (WolverineFx 6, Marten 9.64): модель ошибок и конверт (ADR-026), результат без `Unit`,
  неявный переход домен → приложение, проверки слоёв, карта домена (ADR-027), анализаторы `KOTO001` /
  `KOTO002` (ADR-028), фабрика значения только разбирает, `MustBeValueObjectOrNull` и `MustBePresent` (ревизия ADR-009).
  Готовится `0.5.0-preview.10` (ветка `fix/review-2026-12`, не опубликована): исправления по ревью 2026-12 и повторному
  ревью (ADR-029…039) — конкуренция и повтор команды в том же scope под транзакцией на время хендлера, одна дорога
  событий через outbox, `DomainEventHandler<TEvent>` для правила на два агрегата, идемпотентность (потребитель, событие)
  с отметкой в транзакции работы, HTTP-повторы только с ключом, анализаторы `KOTO003`–`KOTO005`, строгая привязка и
  стартовые проверки, домен без часов, хранилище в памяти Koto.Testing как база.
- **Главный критерий:** код домена читается как спецификация, примеры понятны новичку, сложность берёт на себя
  библиотека. Эталон — `samples/Shop` (компилируется и тестируется в CI); рядом `samples/Shop.WithoutKoto` —
  тот же сервис без Koto. Сниппеты README и скилла копируются из примера: `python3 scripts/sync-snippets.py`
  (CI запускает с `--check`). Меняешь счастливый путь — сначала меняй пример.
- Релиз: bump `<Version>` в `src/Directory.Build.props` → тег `vX.Y.Z` → push → CI `publish.yml` пакует (версия из тега) и пушит все пакеты на nuget.org
  через Trusted Publishing (OIDC + `NuGet/login`, политика на nuget.org для `arigatory/Koto` + `publish.yml`, глоб `Koto.*`); API-ключей с истекающим сроком нет.
- **Ничего лишнего:** до 1.0 совместимость не держим — никаких синонимов, `[Obsolete]`-заглушек и форвардеров.
  Устаревшее удаляется в том же изменении; второй способ сделать то же самое — повод удалить один из них.
- Breaking changes: руководство для потребителей `docs/migrations/<from>-to-<to>.md` (англ., код до/после), на него ссылаются
  README затронутых пакетов («Upgrading from …») и `PackageReleaseNotes` в `src/Directory.Build.props`; `PLAN.md` — русская история релизов.
- Шаблоны (`Koto.Templates`, Phase 5) — НЕ начаты; новые сервисы скаффолдятся вручную по `samples/Shop`.
- Лендинг с документацией — отдельный репозиторий (`/Users/ivan/Learn/arch-learn/koto-web`), страницы пакетов там —
  копии `src/*/README.md`.
- Детальный индекс фаз: `PLAN.md`
- Планы пакетов: `docs/packages/`
- ADR: `adr/ADR-NNN-<slug>.md` по шаблону `ADR_.md`, на русском. Скиллы `domain-modeling` / `grill-with-docs`
  по умолчанию пишут в `docs/adr/0001-….md` — здесь использовать `adr/` и нумерацию `ADR-NNN`.
- Скилл для агентов-потребителей: `skills/koto/` (источник правды, публикуется с репо; `~/.claude/skills/koto` у автора — симлинк на него).
  Меняется вместе с публичным API и README: конвенции, чеклист миграции, `koto-version` во frontmatter.

## Стек (все MIT/Apache 2.0)
- Messaging: **Wolverine** + WolverineFx.Kafka
- Event Sourcing: **Marten** (PostgreSQL)
- ORM: **EF Core 10**
- API: **FastEndpoints** + **Koto.Api.AspNetCore** (`AppResult<T>` → `Envelope<T>`: Minimal API, MVC, FastEndpoints)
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
  `AddTransactionBehavior()` — ошибка (явный отказ `WithoutTransactions()`), валидатор только на команду/запрос.
- Конкуренция (ADR-029, ADR-035): у каждого агрегата токен (`xmin` / `Version`), транзакция БД держится всё время
  хендлера; при конфликте `TransactionBehavior` откатывает всё (трекер, outbox, очередь интеграционных событий, сырой
  SQL) и повторяет команду в том же scope (`AddTransactionBehavior(maxAttempts)`), затем отвечает
  `general.aggregate.conflict` (409). Хендлер может выполниться несколько раз — внешние вызовы идемпотентны.
  Конфликт EF и Marten приходит как BCL `System.Data.DBConcurrencyException`.

### Result, Error, AppResult, Envelope (v0.5, ADR-026, ADR-027)
- Три слоя: домен возвращает `Result` / `Result<T>` (ошибки `Error`), хендлеры — `AppResult` / `AppResult<T>`
  (ошибки `EnrichedError`), API отдаёт `Envelope<T>` `{ success, result, errors[{code,message,field,details}], correlationId, timestamp }`.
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
  (намеренный сброс: `_ = …`); `.Value` без проверки — `KOTO005`. Анализаторы (`src/Koto.Analyzers`, ADR-028, ADR-033)
  едут внутри пакета `Koto.Domain` и проверяют сам репозиторий.
- Время в домен приходит параметром `DateTimeOffset now`; хендлер берёт его из `TimeProvider`. `DomainEvent` часов не читает
  и `OccurredAt` не имеет (момент — поле события из `now`); `IntegrationEvent.OccurredAt` обязателен, его задаёт производитель.
  Проверка — `Layers.DomainShouldNotReadTheClock`.
- HTTP-статус — грубый класс (`*.not-found` 404, `*.already-*`/`*.conflict` 409, `*.rate-limited` 429,
  `*.upstream-unavailable`/`-timeout`/`-failed` 503/504/502, `general.*`/с полем 400, иначе 422), при нескольких
  ошибках решает первая; `KotoApiOptions.Map<TException>(e => error)` для исключений, на которые клиент может
  отреагировать. Остальные исключения — 500. Классификатор один — `ErrorHttpStatus` (API и карта домена). Привязка
  запроса строгая: ненулевое поле (и `null` в `List<string>`, ненулевое `init`-свойство) без значения — 400 с `field`,
  `T?` необязателен; нечитаемое тело — `general.request.malformed`.
- Нет `Maybe<T>` — используем C# nullable (`T?`, `??`, `?.`). Нет `ErrorType` enum — смысл несёт код.

### События
- `IDomainEvent` — внутренний, меняется свободно, никогда не выходит за пределы сервиса.
- `IIntegrationEvent` — внешний контракт, требует версионирования, публикуется в Kafka.
- `IIntegrationCommand` — команда другому сервису (fire-and-forget через Kafka).
- `IIntegrationCommand<TResult>` — команда с ответом (HTTP или Kafka request/reply).
- Правило: префикс `Integration` = пересекает границу сервиса.
- Одна дорога публикации (ADR-030): доменные и интеграционные события пишет в outbox `IUnitOfWork.CommitAsync` в транзакции
  коммита; под транзакцией Wolverine (`AutoApplyTransactions`) доменные события забирает скрейпер Koto
  (`KotoDomainEventScraper`). `PublishDomainEventsFromEntityFrameworkCore` запрещён стартовой проверкой. Доменное → интеграционное —
  `DomainEventTranslator<,>` (детерминированный `EventId`); событие без обработчика — ошибка старта или `[NotPublished]`.
- Правило на два агрегата (ADR-036): второй агрегат меняет `DomainEventHandler<TEvent>` — `Then` (команда через диспетчер),
  `IfRefused` (компенсация), один раз на (обработчик, `EventId`); обработчик доменного события без коммита — ошибка старта;
  VO в доменных событиях переживают очередь (`DomainEventJson`, тест `DomainEvents.ShouldSurviveTheQueue`).
- Потребитель обрабатывает событие один раз на пару (класс потребителя, `EventId`) — `IntegrationEventConsumerBase<T>` (ADR-031);
  отметка пишется в транзакции работы, корреляция — только заголовком (ADR-037).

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
