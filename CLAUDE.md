# Koto — .NET DDD/Microservices Library Suite

Open-source набор NuGet-пакетов для DDD, CQRS, Event Sourcing и Kafka в .NET микросервисах.
Референс-потребитель: **agent-server** (`/Users/ivan/source/koto/repos/sk-agent-demo/koto-agent/apps/agent-server`) — реальный wiring всех слоёв (Domain/Application/Validation/EFCore/FastEndpoints/Observability) через PackageReference.

## Текущий статус
- Все **14 пакетов** опубликованы на nuget.org (профиль `arigatory`); стабильная `0.4.0`, актуальная
  предварительная — `0.5.0-preview.9` от 2026-11-30 (WolverineFx 6, Marten 9.64): модель ошибок и конверт (ADR-026), результат без `Unit`,
  неявный переход домен → приложение, проверки слоёв, карта домена (ADR-027), анализаторы `KOTO001` /
  `KOTO002` (ADR-028), фабрика значения только разбирает, `MustBeValueObjectOrNull` и `MustBePresent` (ревизия ADR-009).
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
- Лендинг с документацией — отдельный репозиторий (`/Users/ivan/source/koto/repos/koto-web`), страницы пакетов там —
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
  понимании). Нужно ли значение, решает тот, кому оно нужно: агрегат — ненулевым параметром, запрос —
  валидатором, явно: `MustBeValueObject(Email.Create)` — обязательно (пропущенное поле — `general.value.is-required`),
  `MustBeValueObjectOrNull(Phone.Create)` — может отсутствовать, но если есть, должно
  пройти фабрику. Необязательность нигде не спрятана: ни в домене, ни в библиотеке.
- Репозиторий: `Add`/`Delete` — синхронные (change tracker), `GetByIdAsync` — async. Коммит = зона UoW.
- Интерфейсы `IRepository` и `IEventSourcedRepository` живут в **Koto.Application** (не в Domain и не в инфраструктуре), рядом с `IUnitOfWork`:
  порт принадлежит слою потребителя (хендлерам); домен — только сущности/VO/события/Result.
- Pipeline behaviors — opt-in через `KotoApplicationOptions`:
  `AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), asm)` + `AddKotoValidation(asm)`.
  Порядок регистрации = порядок исполнения (Logging → Validation → Transaction).
  Behaviors регистрируются как open generic и закрываются по **конкретному** типу команды/запроса.
  `AddKotoApplication` падает при старте, если у команды/запроса нет хендлера (или их несколько).

### Result, Error, AppResult, Envelope (v0.5, ADR-026, ADR-027)
- Три слоя: домен возвращает `Result` / `Result<T>` (ошибки `Error`), хендлеры — `AppResult` / `AppResult<T>`
  (ошибки `EnrichedError`), API отдаёт `Envelope<T>` `{ success, result, errors[{code,message,field,details}], correlationId, timestamp }`.
- Операция без значения — `Result`, заканчивается `return Result.Ok;`. Типа `Unit` нет.
- Доменный исход входит в `AppResult` неявно: `return new OrderNotFound(id);`, `return x.Errors;`,
  `return order.Cancel(reason, now);`. `ForField("email")` / `Enrich<MeetupFull>(full => …)` — только когда хендлеру есть что добавить.
- `Error` **абстрактный**: каждая ошибка — record из каталога (`sealed record OtpExpired(DateTimeOffset At) : Error("identity.otp.expired", "…")`),
  свойства record = гарантированные `details`. Код ≥3 kebab-case сегментов, валидируется при создании.
  Общие: `new Errors.General.NotFound("order", id)`, `ValueIsRequired()`, `InvalidLength(min, max)`.
- Проброс всех ошибок: `return x.Errors;` (`ErrorList` неявно → результат). Первая ошибка — `FirstError`
  (заголовок, статус), пробрасывать её нельзя — ошибка компиляции `KOTO002`.
- `Result.Combine(...)`, `Result.Sequence/Traverse` собирают все ошибки.
- Результат нельзя отбрасывать: `order.Cancel(...);` отдельной строкой — ошибка компиляции `KOTO001`
  (намеренный сброс: `_ = …`). Анализаторы (`src/Koto.Analyzers`, ADR-028) едут внутри пакета `Koto.Domain`
  и проверяют сам репозиторий.
- Время в домен приходит параметром `DateTimeOffset now`; хендлер берёт его из `TimeProvider`.
- HTTP-статус — грубый класс (`*.not-found` 404, `*.already-*` 409, `general.*`/с полем 400, иначе 422), при нескольких
  ошибках решает первая; `KotoApiOptions.Map(...)` для исключений. Исключения — только для неожиданного (500).
- Нет `Maybe<T>` — используем C# nullable (`T?`, `??`, `?.`). Нет `ErrorType` enum — смысл несёт код.

### События
- `IDomainEvent` — внутренний, меняется свободно, никогда не выходит за пределы сервиса.
- `IIntegrationEvent` — внешний контракт, требует версионирования, публикуется в Kafka.
- `IIntegrationCommand` — команда другому сервису (fire-and-forget через Kafka).
- `IIntegrationCommand<TResult>` — команда с ответом (HTTP или Kafka request/reply).
- Правило: префикс `Integration` = пересекает границу сервиса.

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
