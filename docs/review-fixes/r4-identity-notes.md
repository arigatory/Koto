# Раунд 4, поток identity-notes: замечания строителя Identity, пункты 2–5

Источник: `/Users/ivan/source/koto/docs/koto-notes-identity.md` (записан по `7fe0140`). Ветка `fix/rv4-identity-notes` от
`fix/review-2026-12` (`08af321`). Пункт 1 (отказ с последствием) в поток не входит.

Скилл: `wc -w skills/koto/SKILL.md skills/koto/references/*.md` — **8115 до, 8224 после (+109, лимит +150)**.

## 2. Скилл отставал от README: проверка имён в CI

**Перепроверка на текущем коде.** Расхождения из таблицы замечаний (`[NotPublished]`, `DomainEventTranslator<,>`,
`Then`/`IfRefused`, «Wolverine handler after the commit») интегратор раунда 3 уже убрал (`6a74b79`). Смысловая строка
таблицы («реакция после фиксации») в скилле теперь совпадает с README: SKILL.md п. 13 «One road».

**Сделано.** `scripts/check-skill-names.py`, в CI шаг «Every name in the skill exists in the code» сразу после
`sync-snippets --check` (`.github/workflows/publish.yml`).

Что считается именем: инлайн-код (`` `…` ``) вне блоков кода, который целиком — ссылка C#: сегменты-идентификаторы через
точку, у сегмента необязательные `<…>` и `()`, всё может стоять в `[…]` (атрибут). Пример: `IDomainEventHandler<TEvent>`,
`[NoHandler]`, `Result.Ok`, `KotoApiOptions.Map<TException>`. Спан с пробелом, оператором или `;` — код, не ссылка
(`return Result.Ok;`, `string?`); имя файла (`OrderErrors.cs`) — не ссылка. Проверяется каждый PascalCase-сегмент вне
генерик-аргументов (они — заглушки вроде `TEvent`); нужна хотя бы одна строчная буква, поэтому `KOTO001`, `HTTP` не
проверяются. Атрибут `[X]` найден, если есть `X` или `XAttribute`.

Что считается существующим: идентификатор встречается в **коде** (комментарии и строки вырезаны) `src/**/*.cs` или
`samples/**/*.cs`, плюс имена MSBuild-свойств из `src/**/*.csproj|props` (`PackageReleaseNotes`). Отсюда: всё, что
объявляют библиотека и пример (`Order`, `OrderId` рецептов), и имена фреймворков, с которыми библиотека компилируется
(`TimeProvider`, `DbContext`). Имя, оставшееся только в комментарии, не считается — так и остаётся удалённый тип.

Исключения (`NOT_IN_CODE`, у каждого причина в скрипте):

| Имя | Почему |
|---|---|
| `Unit`, `ErrorType`, `EmailIsRequired`, `InvalidState` | названы, чтобы сказать «такого нет» («No `Unit`», «not `InvalidState`») |
| `UseWolverine`, `AddLogging`, `GetDbConnection`, `HotCold`, `User` | API фреймворков, к которым библиотека в коде не обращается напрямую |
| `IMessageStore`, `DeadLetters`, `ReplayMatchingAsync` | API очереди недоставленных Wolverine (пункт 4), доказан тестом `OwnRetryPolicyTests` |
| `Development` | имя окружения ASP.NET Core |
| `MeetupFull`, `Decide` | код пользователя в рецептах, которого нет в `samples/Shop` (Shop ничего не обогащает) |

Файл `references/widget.md` не проверяется: он про npm-виджет koto-agent, другой продукт, его имена живут в том репозитории.

**Доказательство.** На текущем скилле: `skill names: 347 references, all known`. На скилле из `7fe0140` (тот, по
которому писались замечания) скрипт падает с 24 строками, среди них все три имени из замечания:
`SKILL.md:95 NotPublished`, `SKILL.md:122 DomainEventTranslator`, `domain-as-spec.md:181 IfRefused`, а также
`WithoutTransactions`, `UseKotoExceptionHandler`, `AutoApplyTransactions`, `Transactional`,
`PublishDomainEventsFromEntityFrameworkCore`. Новые строки этого потока скрипт тоже поймал (имена API Wolverine) — они
ушли в исключения с причиной. Исправлять в текущем скилле по итогам прогона было нечего, кроме этих исключений.

## 3. Работа после фиксации — интеграционное событие с потребителем в том же сервисе

**Сделано.** Строка в `dotnet-service.md` (таблица «Events and messages»): это штатная дорога, событие ждёт в хранилище
между выкладками, поэтому версионируется; вне сборок контрактов оно в Kafka не уходит; без потребителя молча теряется.
То же в README `Koto.Application` (раздел «Domain events») и `Koto.Messaging.Wolverine` («Publishing integration events»).

**Доказано тестом** `tests/Koto.Messaging.Wolverine.Tests/InternalIntegrationEventTests.cs` (Kafka в Testcontainers,
`UseKotoKafka` + `PublishIntegrationEvents(сборка ParcelContracts)`):
- `LetterRequested : IntegrationEvent` из сборки сервиса, **с** константой `Topic`, и его
  `IntegrationEventConsumerBase<LetterRequested>`: маршрут Wolverine — один, `local://…`; контракт `ParcelShipped`
  рядом — `kafka://…`; после публикации команда потребителя выполнена, топика `tests.letter-requested` в брокере нет.
  Значит, в Kafka событие не уходит, пока его тип не лежит в сборке, переданной `PublishIntegrationEvents`; константа
  `Topic` сама по себе ничего не маршрутизирует.
- `NobodyListens : IntegrationEvent` без потребителя и вне контрактов: маршрутов нет, `PublishAsync` не бросает —
  сообщение молча отброшено. Путь из единицы работы тот же: `EfCoreUnitOfWork` и `MartenUnitOfWork` отдают событие
  в `outbox.PublishAsync`, маршрутизирует Wolverine.

Поведение совпало с ожиданием, кроме второго случая — см. развилку 1.

## 4. Своя политика повторов для обработчика внешней системы и очередь недоставленных

**Проверено (Context7, `/jasperfx/wolverine`; WolverineFx 6.66.1).** Правило одного обработчика — статический
`Configure(HandlerChain chain)` в классе обработчика (`chain.OnException<T>()…`) или атрибуты
(`[ScheduleRetry]`, `[RetryNow]`, `[MoveToErrorQueueOn]`). Правила цепочки читаются раньше глобальных, поэтому
работают поверх политики Koto без второй дороги. Очередь недоставленных: `IMessageStore.DeadLetters`
(`QueryAsync`, `ReplayMatchingAsync`, `SummarizeAllAsync`, `DiscardMatchingAsync`) и CLI
`dotnet run -- storage replay [--exception-type …]` (нужен `return await app.RunJasperFxCommands(args);`).

**Доказано тестами на Postgres** `tests/Koto.Messaging.Wolverine.Postgres.Tests/Retries/OwnRetryPolicyTests.cs`
(`UseKotoDurableOutbox` + `UseKotoInProcessMessaging`, SMTP-заглушка лежит до починки):
1. обработчик с `Configure(HandlerChain)` (50 мс сразу, 100 мс по расписанию, затем DLQ) — ровно 3 попытки и запись в
   недоставленных; обработчик того же исключения без своего правила за то же время получает ≥ 4 попытки по политике
   Koto и в DLQ не попадает;
2. после починки `DeadLetters.ReplayMatchingAsync(query)` — письмо ушло, недоставленных 0;
3. второй хост той же конфигурации с `RunJasperFxCommands(["storage", "replay"])` — код 0, работающий сервис отправил
   письмо;
4. `opts.Policies.OnException<SmtpIsDown>().MoveToErrorQueue()`, добавленный **после** `UseKotoInProcessMessaging`, не
   действует: ≥ 3 попыток, DLQ пуст. README `Koto.Messaging.Wolverine` утверждал обратное («A more specific policy of the
   service … takes priority over this default») — это было неверно, текст и комментарий в
   `InProcessMessagingExtensions.cs` исправлены. См. развилку 2.

**Сделано.** Строка в `dotnet-service.md` с `Configure(HandlerChain)` и способами переиграть DLQ; в README
`Koto.Messaging.Wolverine` раздел «Default consumer retry policy» дополнен примером обработчика, предупреждением о
глобальном правиле и абзацем про очередь недоставленных.

Не проверено: `Configure(HandlerChain)` в наследнике `IntegrationEventConsumerBase<T>` (рецепт скилла ставит SMTP в
обычный обработчик Wolverine, который хранилище не берёт — так и в тесте).

## 5. Дорогое вычисление между чтением и записью

**Сделано.** SKILL.md п. 12: короткое вычисление без сети и побочных эффектов (хэш пароля) может остаться в транзакции,
если до команды стоит ограничитель частоты. То же одной фразой в README `Koto.Application` рядом с `slowTransaction`.
Тестом не доказывалось (формулировка, не поведение).

## Развилки для владельца

1. **Интеграционное событие без маршрута теряется молча** (правило Wolverine для сообщения без маршрута). Опечатка в
   регистрации потребителя или забытая сборка контрактов — и письмо не уходит без единой строки в логе. Варианты:
   (а) оставить, как сейчас написано в скилле и README; (б) стартовая проверка: каждый `IIntegrationEvent` из
   сканируемых сборок имеет потребителя или лежит в сборке контрактов (по образцу «доменное событие без обработчика»);
   (в) единица работы Koto отказывает в коммите, если у события нет ни одного маршрута (`RoutingFor(type)` пуст).
2. **Политика Koto перекрывает глобальные правила сервиса.** `UseKotoInProcessMessaging` ставит `OnException<Exception>`
   первым, и правило сервиса, добавленное позже, не срабатывает никогда. Варианты: (а) так и оставить, путь для
   сервиса — `Configure(HandlerChain)` (сейчас в документации); (б) Koto ставит свою политику последней (например,
   через `IWolverineExtension`, исполняемое после конфигурации хоста), чтобы правила сервиса по типу исключения
   выигрывали независимо от порядка вызовов.

## Чужие файлы

`src/Koto.Messaging.Wolverine/InProcessMessagingExtensions.cs` — только комментарий о приоритете правил. Остальное:
скилл, README `Koto.Application` и `Koto.Messaging.Wolverine`, CI, новый скрипт и тесты. Руководство миграции не
менялось: ломающих изменений нет.

## Проверки

- `dotnet build Koto.slnx --no-incremental`: 0 предупреждений, 0 ошибок.
- `Koto.Messaging.Wolverine.Tests` 45/45, `Koto.Messaging.Wolverine.Postgres.Tests` 57/57.
- `python3 scripts/sync-snippets.py --check` — чисто; `python3 scripts/check-skill-names.py` — 347 ссылок, все известны.
