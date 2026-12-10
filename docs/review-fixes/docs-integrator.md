# Поток docs-integrator: документация релиза 0.5.0-preview.10

Ветка `fix/review-2026-12` (worktree `rv-integration`), поверх слияния шести потоков (`84c3af5`). Код библиотеки не
менялся, кроме XML-доков (см. «Правки в коде»). Задание: `/Users/ivan/source/koto/docs/koto-review-2026-12/fix-briefs/docs-integrator.md`.

## Что сделано

| Пункт задания | Результат |
|---|---|
| 1. Гайд миграции | `docs/migrations/0.4-to-0.5.md`: раздел «From 0.5.0-preview.9 to preview.10» (15 подразделов с кодом до/после из «Ломающих изменений» всех шести потоков, список из 9 изменений, которые не видит компилятор). Шапка гайда переведена на preview.10; таблица «Compile errors» +18 строк (KOTO001–005, `OccurredAt`, `PartitionKey`, `RepositoryContext`, `UseKotoKafka`, стор идемпотентности, корреляция, `HttpErrors`, `ReadResultAsync`, `FetchBatchAsync`, `Envelope`); «Removed API» +7 строк; чек-лист +10 пунктов (11–20). Исправлены места основного текста, ставшие неверными: `Errors.General.NotFound`, `validation.rule.failed`, рецепт своего `IUnitOfWork` (§7) |
| 2. Скилл | `skill-version` 0.5.1 → 0.6.0, `koto-version` 0.5.0-preview.10. `SKILL.md`: новая таблица «What the build and the start already check» (17 правил → механизм: анализатор / стартовая проверка / привязка / тест), конвенции переписаны: где правило ушло в механизм — одна фраза; новые конвенции 12 (одна команда — один агрегат), 14 (команда может выполниться дважды), 17 (события только через outbox), 19 (HTTP-клиент). `references/dotnet-service.md`: пакеты и пространства имён под новый API, EF-рецепт (owned/`AutoInclude`, токен, `RepositoryContext`, свой UoW), Program.cs с `AddKotoEFCore` + outbox + in-process, разделы «A worker or console without ASP.NET», «Concurrency and repeated commands», «Events and messages» (транслятор, публикатор, каскад, `[NotPublished]`, Kafka и `PartitionKey`, потребитель и идемпотентность), «Calling another service» (`WithIdempotencyKey`, передача вызова в `ReadResultAsync`), тесты (7 однострочных, `Scenario`, in-memory). `references/domain-as-spec.md`: события без часов, `[NotPublished]`, `Guid.NewGuid` только в id, раздел «A rule over two aggregates» (три способа, чего не делать), 7 однострочных тестов, `Scenario`, дифф карты домена. `references/error-model.md`: KOTO003–005, нет общего «не найдено», строгая привязка, коды `validation.<rule>.failed`, новые классы статусов, `Map<TException>`, 499, чек-лист «From 0.5.0-preview.9 to preview.10». `references/workflow.md`: помощники тестов, правило «механизм лучше текста» |
| 3. `PLAN.md` | запись `v0.5.0-preview.10` (7 пунктов по ADR-029…034 и документации) |
| 4. `src/Directory.Build.props` | `<Version>0.5.0-preview.10</Version>`, `PackageReleaseNotes` со ссылкой на раздел гайда |
| 5. `CLAUDE.md` | статус (готовится preview.10, не опубликована), одна дорога валидации и стартовые проверки, конкуренция (ADR-029), коды ошибок и KOTO003–005, `Errors.General.NotFound` убран, время и события, классы статусов и `Map<TException>`, строгая привязка, одна дорога публикации и скрейпер Koto, идемпотентность потребителя. Строки про референс-потребителя и лендинг не тронуты |
| 6. README пакетов | раздел «Upgrading from 0.5.0-preview.9» со ссылкой на новый раздел гайда: добавлен в Domain, Application, Validation, Api.AspNetCore, Api.FastEndpoints, Infrastructure.EFCore, Infrastructure.Http; дополнен в EventSourcing.Marten, Messaging.Wolverine, Messaging.Wolverine.Postgres, Observability, Scheduling, Testing. Testing.Integration — только добавления, раздела нет. Таблицы: строка in-memory персистентности в Koto.Testing (просьба app-api-domain); абзацы про `AutoApplyTransactions` в EFCore и Wolverine.Postgres; пример транслятора в Messaging.Wolverine (не компилировался без `OccurredAt`); пример правила `Map(e => …)` в Api.AspNetCore заменён (старый показывал уже встроенный класс 429); `new AggregateConflict()` → `new AggregateConflict(Attempts: 1)` в README Api.AspNetCore / Api.FastEndpoints; Koto.Validation — коды правил. Корневой `README.md`: закрепление скилла `@v0.5.0-preview.10` |
| 7. `docs/principles/*` | `ddd.md`: события без часов, одна дорога публикации, `[NotPublished]`, агрегат целиком, конкуренция, проверка часов, новый раздел «Правило на два агрегата», доменный сервис — чистая функция в домене (порт с вводом-выводом — в Application). `errors-and-results.md`: нет общего «не найдено», классы статусов, гарантии (анализаторы, старт, привязка, три теста), ответ на исключения без `GlobalExceptionHandler`. `naming.md`: коды (`validation.<rule>.failed`, `general.aggregate.conflict`, `general.remote.*`), KOTO003/004. `architecture.md`: поток данных — повтор команды, транслятор вместо публикации из обработчика доменного события |
| Ревизия ADR-030 (merge-notes) | Шапка «Ревизия 2026-12-10», пометки в §3.1, §3.4 (`OccurredAt` задаёт `Translate`, база ставит только `EventId`), §3.5 (проверка ищет `DomainEventScraper<,>`), зачёркнутое последствие про `AutoApplyTransactions`, новый §6 «хендлер под транзакцией Wolverine»: `KotoDomainEventScraper`, почему это не вторая дорога, чем доказано, ограничение для интеграционных событий. ADR-029 §2.4 приведён в соответствие (скрейпер Koto вместо маркера под скрейпинг Wolverine) |

Объём скилла: раздел конвенций `SKILL.md` сократился с 1089 до 903 слов при девяти новых правилах; таблица механизмов —
339 слов. Скилл в целом вырос (новые рецепты: воркер, события, HTTP, два агрегата, конкуренция), сократились правила,
которые теперь проверяет механизм: «назови транслятор `*Handler`», `ICorrelationIdAccessor` руками, валидатор только на
команду, «не забудь транзакцию», «код ошибки ≥3 сегментов», «результат не отбрасывать» и другие стали строкой таблицы.

## Проверка

- `python3 scripts/sync-snippets.py` — «updated: nothing»; `--check` — «out of date: nothing».
- `dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок.
- `dotnet test samples/Shop/Shop.Tests` — 36/36; `samples/Shop.Behaviour.Tests` — 40/40; `tests/Koto.Testing.Tests` — 137/137.

## Правки в коде (только XML-доки)

- `src/Koto.Api.AspNetCore/KotoApiOptions.cs`: пример `Map<DbUpdateConcurrencyException>(_ => new AggregateConflict())` не
  компилировался (у записи параметр `Attempts`) → `new AggregateConflict(Attempts: 1)`; пример `Map(e => …rate-limited… 429)`
  показывал встроенное поведение → пример с `billing.` и 402.
- `src/Koto.Api.FastEndpoints/ServiceCollectionExtensions.cs`: тот же пример `AggregateConflict`.

## Расхождения

1. **[Исправлено интегратором: очередь на `KotoDbContext`, её забирает и скрейпер Koto; тест в `ExactlyOnceDeliveryTests`.]** **Интеграционное событие из хендлера под `AutoApplyTransactions()` пропадает молча.** `WolverineIntegrationEventPublisher`
   кладёт событие в `EfCoreUnitOfWork` scope (`IIntegrationEventOutbox.Enqueue`), а Wolverine коммитит транзакцию сам и
   `IUnitOfWork.CommitAsync` не вызывает; `KotoDomainEventScraper` забирает только доменные события. Исключения нет,
   стартовой проверки нет. Документация (ADR-030 §6, README EFCore, скилл) велит возвращать событие каскадом. Предложение
   на следующий релиз: скрейпер Koto забирает и очередь интеграционных событий единицы работы, либо публикатор бросает,
   когда scope коммитит Wolverine.
2. **Свой `IUnitOfWork` поверх `KotoDbContext`.** Рецепты в гайде (§7) и в скилле вызывали `SaveChangesAsync` при
   событиях на агрегатах — с preview.10 это `InvalidOperationException` (`DomainEventsTaken()` внутренний). Рецепты
   исправлены: события забираются `ClearDomainEvents()` до сохранения. Сообщение исключения советует только
   `IUnitOfWork.CommitAsync()` — автору собственной единицы работы оно не помогает; стоит дописать про `ClearDomainEvents()`.
3. `docs/review-fixes/app-api-domain.md:118` и `adr/ADR-034-sensors-instead-of-conventions.md:120` содержат
   `new AggregateConflict()` без аргумента (не компилируется). Не правил: это отчёт потока и текст принятого ADR; в
   гайд миграции пример попал в исправленном виде (другое исключение).
4. Отчёт ef-consistency (контракт с Marten) и ADR-030 §3.3 говорят, что конфликт приходит как `DBConcurrencyException`;
   `TransactionBehavior` кроме того повторяет `DbException` с SQLSTATE 40001/40P01/23505 — гайд описывает оба случая.
5. Открытые вопросы потоков, не решённые интегратором: `EnrichmentGuard` дублирует `ErrorCatalog.EnrichmentShouldBeComplete`
   (analyzers-testing предлагает оставить рантайм-страж только предупреждением); имя `Envelope` в `Koto.Application` и
   Wolverine (задокументирован алиас); строгая привязка не покрывает параметры GET из query string; проверка маршрутов
   доменных событий видит только EF-агрегаты; `ToHttpResult`/`ToActionResult` в Minimal API/MVC не берут корреляцию сами
   (messaging-obs).
6. Исторические планы `docs/packages/05-http.md`, `11-scheduling.md`, `16-error-model-envelope.md` упоминают старые
   сигнатуры (`ServerUnexpected`, `FetchBatchAsync(int offset, …)`). Это планы фаз, а не документация; не правил.

## Не сделано

- Тег и публикация: по заданию не ставились. Перед тегом — полный `dotnet test Koto.slnx` (Testcontainers) и Release
  `dotnet pack`, как требует `skills/koto/references/publishing.md`.
- Лендинг (`koto-web`) не синхронизирован: он копирует README пакетов и деплоится по команде.
