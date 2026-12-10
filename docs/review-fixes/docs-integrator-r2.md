# Поток docs-integrator, раунд 2: документация 0.5.0-preview.10 после повторного ревью

Ветка `fix/review-2026-12` (worktree `rv-integration`), поверх слияния пяти потоков раунда 2 (`bf78679`). Задание:
`/Users/ivan/source/koto/docs/koto-review-2026-12/fix2-briefs/docs-integrator.md`. Версия остаётся `0.5.0-preview.10`
(не публиковалась): тексты раунда 1 дополнены и исправлены, отдельного «preview.10 → preview.10» нет — гайд и README
описывают переход preview.9 → итоговый preview.10.

## Что сделано

| Пункт задания | Результат |
|---|---|
| 1. Гайд миграции | `docs/migrations/0.4-to-0.5.md`, раздел preview.9 → preview.10. **Убрано то, что раунд 2 отменил:** «No database transaction while the handler runs» (короткая транзакция ADR-029), повтор «в новом scope», конструктор `TransactionBehavior` с `IServiceScopeFactory`, пример `#pragma warning disable KOTO005`, «`processed_messages` пересоздаётся», алиас `using Envelope = Wolverine.Envelope`, `ApplyKotoDefaults` в хосте с конфигуратором. **Добавлено из «Ломающих изменений» r2:** транзакция на время хендлера и откат всего при повторе, `INonTransactionalCommand` для медленных вызовов, присоединение к транзакции Wolverine, телеметрия повтора; `SaveChanges` в явной транзакции бросает; `IUnitOfWork.CurrentTransaction`; `DomainEventHandler<TEvent>` (до/после), сериализатор Wolverine и `DomainEventJson.Configure`, `ICqrsDispatcher` в Wolverine-хендлере, события ES-агрегатов без `[NotPublished]`; полный новый контракт `IProcessedMessageStore`, `IMessageContext` у потребителей, `koto.consumed_messages` и rolling deploy, корреляция только заголовком; `T?` без `= null`, `null` в элементах, `init`-свойства, единый `general.request.malformed`, query string FastEndpoints; порядок behaviors; проверка зависимостей без конструирования и запоминание провала; KOTO003 по цепочке конструкторов, KOTO004 только целым сегментом, KOTO005 понимает паттерны/`switch`/`Combine`/LINQ; `RequestInvalid` → `UpstreamFailed` (502); `ErrorHttpStatus`; карта домена (строка привязки, доменные сервисы); `ShouldBeCovered`, `Scenario.Fails`, хранилище в памяти как база, `DomainEvents.ShouldSurviveTheQueue`. Список «Not caught by the compiler» 9 → 12 пунктов; «Removed API» +4 строки; «Compile errors» +6 строк (алиас `Envelope` заменён строкой про `IMessageContext`); чек-лист 11–20 дополнен |
| 2. Скилл | **11 062 → 8 118 слов** (`wc -w skills/koto/SKILL.md skills/koto/references/*.md`; без widget/publishing — 7 292). `SKILL.md` 1 844 → 1 364: таблица «What the build, the start and the tests already check» (строка = правило + механизм, без объяснений; +6 строк раунда 2), конвенции 21 → 16 (подробности API/персистентности/HTTP ушли в `dotnet-service.md`, где они уже были). `domain-as-spec.md` 2 178 → 1 808: правило на два агрегата через `DomainEventHandler<TEvent>` с `IfRefused` и рецептом компенсации; поля события — факты в словах домена, VO разрешены (ADR-036); восемь однострочных тестов (+`DomainEvents.ShouldSurviveTheQueue`) — единственный список в скилле. `dotnet-service.md` 3 192 → 2 407: дубль доменного кода убран (ссылка на `domain-as-spec.md`), валидатор — `PlaceOrderValidator` из Shop и правило «хендлер разбирает сам», свой UoW — ссылка на README EFCore, раздел конкуренции по ADR-035, таблица событий с `DomainEventHandler`, exactly-once потребителя, тесты и `Scenario` с `InMemoryRepository(InMemoryUnitOfWork)`, два конфликта имён (`Envelope`, `ICommand` после file-scoped `namespace`). `error-model.md` 2 641 → 1 333: дубли примеров хендлера и домена убраны, таблица правил валидации, один классификатор статусов, миграция — только то, чего не скажут компилятор/старт/тесты (старые чек-листы previews 1…9 свёрнуты в абзац со ссылкой на гайд) |
| 2а. Противоречие nullable | Одно правило: присутствие в запросе определяет тип (`T` обязателен, `T?` нет — строгая привязка). Фраза «A nullable type alone does not make a value optional» убрана из `domain-as-spec.md`; в README Koto.Validation переформулирована: «для валидатора решает правило, не тип; привязка идёт по типу» |
| 3. ADR | ADR-029: статус «✅ Принято, ревизовано ADR-035» со ссылкой, пометки в §2.2 п.3 и §2.3. ADR-030: строка ревизии в шапке, пометка в §3.5, новый §7 (outbox на каждый коммит и откат конвертов, `DomainEventsCommitGuard`, проверка маршрутов без ES-событий, `DomainEventHandler` и `DomainEventJson`) |
| 4. Прочее | `PLAN.md`: пункты 8–11 (ADR-035…039), правки пунктов 1, 3, 6, 7. `PackageReleaseNotes`: транзакция и повтор, `DomainEventHandler`, отметка потребителя, `koto.consumed_messages`, хранилище в памяти. `CLAUDE.md`: статус (ADR-029…039), принцип разбора значения в хендлере, порядок behaviors и проверка без конструирования, конкуренция по ADR-035, классификатор и строгая привязка, правило на два агрегата, отметка потребителя. README: разделы «Upgrading from 0.5.0-preview.10» в Api.AspNetCore, Api.FastEndpoints и Koto.Testing слиты в «from 0.5.0-preview.9» (preview.10 не выходил; строка про `KotoJson.MissingValues` убрана — в preview.9 его не было); Koto.Testing — строка `DomainEvents` в таблице и абзац о тесте; Infrastructure.Http — абзац «Mind the command» по ADR-035 и `RequestInvalid` → `UpstreamFailed`; Infrastructure.EFCore — транзакция на время хендлера, `SaveChanges` в явной транзакции; Koto.Validation — фраза о nullable. `docs/principles`: `ddd.md` (разбор в хендлере, конкуренция ADR-035, `DomainEventHandler`), `errors-and-results.md` (привязка, порядок behaviors, `ForField` в хендлере), `architecture.md` (поток данных) |
| 5. Проверка | см. ниже |

## Правки в коде

**Исправлен баг (найден при сверке скилла с кодом):** стартовая проверка in-memory стора
(`ProcessedMessageStoreStartupCheck`, поток consumers N9) искала `IProcessedMessageStore` только в конструкторах
хендлеров. `DomainEventHandler<TEvent>` получает стор параметром `HandleAsync`, поэтому сервис, у которого
дедуплицируют только обработчики доменных событий, стартовал вне `Development` на in-memory сторе молча — дедупликация
терялась при рестарте. Теперь проверка смотрит и параметры метода хендлера. Тест
`ProcessedMessageStoreStartupCheckTests.The_in_memory_store_outside_development_stops_a_host_with_domain_event_handlers`
(до правки красный: `Expected error to be InvalidOperationException, but found <null>`).

## Проверка

- `python3 scripts/sync-snippets.py` — «updated: nothing»; `--check` — «out of date: nothing».
- `dotnet build Koto.slnx --no-incremental` — 0 предупреждений, 0 ошибок.
- `samples/Shop/Shop.Tests` 36/36, `samples/Shop.Behaviour.Tests` 41/41, `tests/Koto.Testing.Tests` 147 + 1 skipped
  (намеренный, часть проверки покрытия), `tests/Koto.Messaging.Wolverine.Tests` 46/46,
  `tests/Koto.Messaging.Wolverine.Postgres.Tests` 54/54 (Testcontainers).

## Расхождения

1. **[Исправлено, см. «Правки в коде».]** In-memory стор не останавливал старт сервиса только с `DomainEventHandler`.
   ADR-037 описывает проверку как «хендлер с `IProcessedMessageStore` в конструкторе» — теперь и в параметрах метода.
2. **`PlaceOrderValidator.MustBePresent()` в эталоне дублирует строгую привязку.** `Lines` — ненулевой
   `IReadOnlyList<PlaceOrderLine>`, привязка уже отвечает `general.value.is-required` (строка `binding` в карте домена
   с полем `lines`). Валидатор в Shop остался единственным, а его правило никогда не срабатывает через HTTP. Скилл
   показывает его как пример (источник правды — Shop), но формулирует `MustBePresent` как «то, что тип не может
   выразить». Предложение: в Shop показать валидатор с правилом, которое тип не выражает (`Must(…).WithErrorCode(…)`
   или `MustBeValueObjectOrNull`), или убрать валидатор совсем.
3. **Отчёт event-road, «Окно at-least-once (до интеграции…)»** — после `bf78679` отметка пишется в транзакции
   реакции для EF Core + Postgres-стора в той же базе; окно остаётся для Marten, in-memory стора и стора в другой базе
   (так и записано в README и скилле). Совет в r2-event-road «убрать советы про идемпотентность второй операции»
   выполнен с этой оговоркой.
4. **Отчёт consumers советует** в тесте `new global::Wolverine.Envelope(e)`, гайд и скилл следуют этому; отдельной
   конвенции про алиас больше нет.
5. Наследие раунда 1, не правилось (тексты принятых ADR и отчётов): `new AggregateConflict()` без аргумента в
   `docs/review-fixes/app-api-domain.md` и ADR-034; старые сигнатуры в планах фаз `docs/packages/05-http.md`,
   `11-scheduling.md`, `16-error-model-envelope.md`.
6. **Открытые ограничения, описанные в ADR и README, не баги:** GET-параметры не проверяются строгой привязкой;
   зависимости из фабрик (`AddScoped(sp => …)`) стартовая проверка не видит; Marten-потребитель под транзакцией Wolverine
   — at-least-once; карта домена не показывает условий отказов (ADR-039 §2.8).

## Не сделано

- Тег и публикация не ставились (по заданию). Перед тегом — полный `dotnet test Koto.slnx` и Release `dotnet pack`
  (`skills/koto/references/publishing.md`).
- Лендинг `koto-web` не синхронизирован: копирует README пакетов и деплоится по команде.
- `skill-version` оставлен `0.6.0`: эта версия скилла ещё не публиковалась вместе с пакетами.
