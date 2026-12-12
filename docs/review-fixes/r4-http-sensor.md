# Раунд 4, поток http-sensor: датчик исходящего HTTP в транзакции команды (A2) и текст 1102 по фактам (B7)

Бриф: `/Users/ivan/source/koto/docs/koto-review-2026-12/fix4-briefs/http-sensor.md`, решения владельца A2 и B7
(`owner-decisions-4.md`). Ветка `fix/rv4-http-sensor` от `fix/review-2026-12` (`22a0821`).

## 1. A2: датчик

| Условие A2 / брифа | Как сделано | Тест |
|---|---|---|
| Любой клиент из `IHttpClientFactory` | `AddKotoObservability` ставит `OutgoingCallHandler` через `ConfigureHttpClientDefaults`: первым в цепочку каждого именованного и типизированного клиента, поэтому вызов с повторами resilience считается один раз | все тесты `OutgoingCallSensorTests` (именованный клиент со своим primary handler) |
| Вызов из хендлера команды | `Warning` (событие **1110**): команда, метод, адрес без query; `koto.transaction.http_calls` +1 с тегами `koto.request.type`, `http.request.method`, `server.address` | `A_call_from_a_command_is_a_warning_with_the_command_the_method_and_the_address_without_the_query` (query с номером карты в логе не появляется) |
| Вызов из обработчика доменного события ловится | Попытка лежит в `AsyncLocal`, который ставит `TransactionBehavior`; обработчики событий бегут в `CommitAsync` внутри неё и видят ту же попытку. В предупреждении — имя команды | `A_call_from_a_domain_event_handler_counts_for_the_command` |
| Вне транзакции команды — тишина | Нет попытки в потоке → ни лога, ни счётчика: запрос, `INonTransactionalCommand`, код вне диспетчера | `A_call_outside_a_command_transaction_says_nothing` (прямой вызов и запрос через диспетчер) |
| Не чаще раза в минуту на пару «команда + адрес», счётчик на каждый вызов | Синглтон `OutgoingCallSensor`: последний момент предупреждения на пару (тип команды, `scheme://authority/path`), часы из `TimeProvider` контейнера | `The_warning_comes_once_a_minute_for_a_command_and_an_address_and_every_call_counts`: 5 вызовов → 3 предупреждения (две пары, затем через 61 с снова первая), счётчик 5 |
| Koto.Application без HTTP-пакета | В Koto.Application только `CommandTransaction.CountOutgoingCall()` (публичный, без HTTP-типов) и счётчик попытки в `RunningCommand` | сборка; `Koto.Application.csproj` не менялся |
| — | `AddKotoObservability` дважды → один обработчик | `Observability_added_twice_counts_a_call_once` |

Текст 1110:

```
PayCommand called POST https://api.yookassa.ru/v3/payments while its transaction was open: the database connection
stays taken until the answer comes, and the call is made again when the command repeats after a conflict. A call to
another system belongs before or after the command. Logged once a minute for this command and address;
koto.transaction.http_calls counts every call
```

**Почему Koto.Observability** (бриф: выбрать из `Koto.Api.AspNetCore` / `Koto.Infrastructure.Http` / `Koto.Observability`):

- RBG вызывает `AddKotoObservability` в `ServiceDefaults/Extensions.cs` — один раз на каждый сервис, API и воркеры.
- Оба настоящих случая из review4-core Н4-3 (Wallet → ЮKassa) и Expo-пуши — сырые `services.AddHttpClient<…>`, не
  `AddServiceHttpClient`: в Koto.Infrastructure.Http датчик их не увидел бы (на RBG `AddServiceHttpClient` только у
  Events → Wallet).
- Koto.Api.AspNetCore не вызывается в воркерах, а консьюмеры тоже отправляют команды.
- Пакет и так экспортирует метрики `Koto`: счётчик без экспорта бесполезен.
- Цена: `Microsoft.Extensions.Http` 10.0.7 явной ссылкой в Koto.Observability (транзитивно он уже был через
  Serilog.AspNetCore / ASP.NET Core). Хост без `AddKotoObservability` (например, `samples/Shop`) датчика не получает —
  см. развилку 1.

## 2. B7: текст 1102

`TransactionBehavior.RunOnceAsync` после `BeginTransactionAsync` открывает попытку (`RunningCommand.BeginAttempt`),
в `finally` передаёт её счётчик в `ReportSlow`. Попытка своя у каждого повтора: вызовы проигравшей попытки в текст
выигравшей не попадают (`Every_attempt_counts_its_own_calls`: 3 вызова и конфликт, затем 1 вызов → «1»).
Ветка 1103 (проигранная гонка за строку) не тронута. Оба варианта 1102 — одно событие (`EventId 1102`, имя `Slow`);
второй через `LoggerMessage.Define`, потому что генератор не даёт одно id дважды в классе.

| Попытка | Текст |
|---|---|
| были вызовы | `X held its transaction for 812 ms, longer than 500 ms; outgoing calls inside it: 2. Its database connection was busy all that time: a call to another system belongs before or after the command, or the command is an INonTransactionalCommand` |
| не было | `X held its transaction for 812 ms, longer than 500 ms, and made no outgoing calls: the command waited for rows or ran long queries` |

Тесты: `TransactionDurationTests.A_slow_transaction_with_outgoing_calls_says_how_many`,
`A_slow_transaction_without_outgoing_calls_says_it_waited_for_rows_or_ran_long_queries`, `Every_attempt_counts_its_own_calls`,
`Outside_a_command_transaction_nothing_is_counted`; сквозной — `OutgoingCallSensorTests` (настоящий HTTP-клиент,
порог 0 → 1102 «outgoing calls inside it: 1»). Хвост «or the command is an INonTransactionalCommand» уйдёт вместе с
`INonTransactionalCommand` (порядок владельца: удаление — отдельный шаг).

Цена на горячем пути: одна запись в `AsyncLocal` и объект `Attempt` (тип + int) на попытку команды; запросы не платят.

## Ломающие изменения (до/после, англ.)

Nothing in the public API is removed or renamed. Behaviour that dashboards and alerts see changes:

**The slow transaction warning (`TransactionBehavior[1102]`) says what the attempt did.**

Before:

```
PlaceOrder held its transaction for 812 ms, longer than 500 ms: its database connection was busy all that time. A call
to another system belongs before or after the command, or the command is an INonTransactionalCommand
```

After, with `AddKotoObservability` (it counts the calls of every `HttpClient` from `IHttpClientFactory`; SMTP, gRPC
and clients made with `new HttpClient()` are not seen):

```
PlaceOrder held its transaction for 812 ms, longer than 500 ms; HTTP calls through IHttpClientFactory inside it: 2. Its
database connection was busy all that time: a call to another system belongs before or after the command
PlaceOrder held its transaction for 812 ms, longer than 500 ms, and made no HTTP calls through IHttpClientFactory: the
command waited for rows or ran long queries
```

After, without `AddKotoObservability` (nothing counts the calls):

```
PlaceOrder held its transaction for 812 ms, longer than 500 ms: its database connection was busy all that time. HTTP
calls are not counted in this service (AddKotoObservability counts those through IHttpClientFactory), so the cause is
not known: a call to another system inside the command, a wait for rows or a long query
```

An alert that matches the message text of 1102 needs the new wording; one on the event id keeps working.

**`AddKotoObservability` watches outgoing HTTP calls inside a command transaction.** Every client from
`IHttpClientFactory` gets a handler first in its chain. A call while a command (or its domain event handler) holds its
transaction is logged at `Warning`, event 1110, once a minute per command, method and host, and counted in
`koto.transaction.http_calls`. Nothing to change in code; to find such calls, look for event 1110 or the counter:

```csharp
// Before: the HTTP call held the connection, nothing named it.
public async Task<AppResult> HandleAsync(Pay command, CancellationToken ct)
{
    var wallet = await wallets.GetByIdAsync(command.WalletId, ct);
    var payment = await yooKassa.CreateAsync(command.Amount, ct); // warning 1110 now
    return wallet.Reserve(payment.Id, command.Amount);
}

// After: the call goes before the command (the endpoint or the job calls the gateway, then sends the command with its
// result), or the command takes an idempotency key and the gateway is called after the commit.
```

New public members: `Koto.Application.CommandTransaction.CountOutgoingCall()` and `services.WatchOutgoingCalls()` (the
mark `OutgoingCallsWatched`) — for a host that counts another kind of call (gRPC, SMTP) the same way.

## Что поменять в скилле (интегратору)

`skills/koto/SKILL.md`, конвенция 12 (строка про пул), дописать после `koto.transaction.duration`:

> `AddKotoObservability` watches every `HttpClient` from `IHttpClientFactory`: a call inside a command transaction (its
> handler or a domain event handler) is a `Warning` (event 1110: command, method, address) once a minute per command,
> method and host, and counts in `koto.transaction.http_calls`; the slow transaction warning (1102) gives the number of
> such calls, or says there were none (the command waited for rows or ran long queries). SMTP and gRPC are not seen;
> without `AddKotoObservability` 1102 says the calls are not counted.

`skills/koto/references/dotnet-service.md`, раздел про внешние вызовы / наблюдаемость: одну строку «KOTO007 видит
вызов при сборке в своём проекте, датчик Koto.Observability — в рантайме в любом проекте (порт в Application,
реализация в Infrastructure)».

## Тексты для файлов интегратора

- `CLAUDE.md`, абзац «Конкуренция»: «долгие транзакции видны в `koto.transaction.duration`» → «долгие транзакции видны в
  `koto.transaction.duration`, а исходящий HTTP в транзакции — в Warning 1110 и `koto.transaction.http_calls`
  (Koto.Observability, любой клиент `IHttpClientFactory`); 1102 называет число таких вызовов попытки».
- `docs/migrations/0.4-to-0.5.md`, раздел preview.9 → preview.10: блок из «Ломающие изменения» выше.
- `PLAN.md`: «датчик исходящего HTTP в транзакции команды (A2): Koto.Observability, Warning 1110 раз в минуту на
  команду, метод и хост, `koto.transaction.http_calls`; 1102 по фактам попытки (B7), без датчика — «вызовы не
  считаются» (решение 10)».
- `src/Directory.Build.props`, `PackageReleaseNotes`: «Koto.Observability watches outgoing HTTP inside a command
  transaction (event 1110, koto.transaction.http_calls); the slow transaction warning 1102 names the number of calls».

## Развилки для владельца (раунд 4; закрыты решениями 10 и 11, см. ниже)

1. **Датчика нет — 1102 говорит «made no outgoing calls» неправду.** Вызовы видит только датчик: хост без
   `AddKotoObservability` (`samples/Shop`, сервис со своей настройкой Serilog/OTel) или вызов мимо `IHttpClientFactory`
   (`new HttpClient()`, gRPC, SMTP, SDK со своим клиентом) — счётчик 0, и текст уверенно говорит «ждала строки».
   Сделано буквально по B7 (два текста). Варианты:
   - (а) оставить как есть;
   - (б) `AddKotoObservability` отмечает «вызовы в этом процессе считаются» (статический флаг в Koto.Application), без
     отметки 1102 пишет третий текст: «outgoing calls are not watched here (add Koto.Observability)». Рекомендую (б):
     дёшево и не врёт; вызов мимо фабрики остаётся слепым пятном, его закрывает только (в);
   - (в) слушать `ActivitySource "System.Net.Http"` из Koto.Application (BCL, без пакета): ловит любой `HttpClient`,
     но создаёт активности и заголовки `traceparent` у сервисов, которые трассировку не включали.
2. **«Адрес» в ключе троттлинга — с путём.** По брифу ключ — команда + адрес без query, и в пути часто id
   (`/v3/payments/2f1c…`): тогда каждое новое id — новое предупреждение, троттлинг почти не работает (память
   ограничена: 10 000 пар, дальше забываются старше минуты, иначе все). Варианты: (а) как сейчас; (б) ключ — команда +
   метод + `scheme://host:port`, в тексте — полный путь первого вызова за минуту. Рекомендую (б).
3. **Id события 1110.** 1104…1109 оставил потоку lock (сообщение «команда сдалась — подскажи LockAsync», B6).

## Чужие файлы

- `src/Koto.Application/Pipeline/TransactionBehavior.cs` (поток lock): только 1102 и данные для него — строка
  `RunningCommand.BeginAttempt(typeof(TRequest))` после `BeginTransactionAsync`, параметр `outgoingCalls` у `ReportSlow`,
  два шаблона 1102. Остальное (классификация, повторы, 1101, 1103, опции) не тронуто. Сводный `<summary>` класса
  («usually by a call to another system inside the command») не менял — при слиянии с lock стоит заменить на «the
  warning says whether the attempt called other systems».
- `src/Koto.Application/CQRS/NestedCommandException.cs` (`RunningCommand`): добавлены `BeginAttempt`,
  `CountOutgoingCall`, класс `Attempt`; `Enter`/`Leave`/`EnsureNone` не тронуты.
- `adr/ADR-043-handler-sensors.md`: раздел «Ревизия 2026-12-12» в конце.

## Что удалено

Ничего. `src` по владению: +≈190 строк (`OutgoingCallSensor.cs` 120, `CommandTransaction.cs` 16, `RunningCommand` +26,
`TransactionBehavior` +14/−4, регистрация +22).

## Решения владельца 5 (2026-12-12)

Ветка перемотана на `fix/review-2026-12` (`b55075a`, 1291 тест).

| Пункт | Сделано | Тест |
|---|---|---|
| 10 (б): отметка «вызовы считаются» | `services.WatchOutgoingCalls()` (Koto.Application, `CommandTransaction`) регистрирует отметку `OutgoingCallsWatched`; `AddKotoObservability` её ставит; `TransactionBehavior` получает её необязательным параметром конструктора. Отметка в DI, а не в статике: два сервиса в одном процессе (тесты) не мешают друг другу, порядок регистраций не важен | `TransactionDurationTests.A_slow_transaction_in_a_service_that_does_not_count_its_calls_says_they_are_not_counted` |
| 10: второй текст | «…and made no HTTP calls through IHttpClientFactory: the command waited for rows or ran long queries»; первый — «HTTP calls through IHttpClientFactory inside it: N» | `…_with_outgoing_calls_says_how_many`, `…_without_outgoing_calls_says_…` |
| 10: без INonTransactionalCommand | Убрано из всех трёх текстов 1102, из doc `CommandTransaction` и из абзаца 1102 в README Koto.Application (остальные упоминания в README и `src` — поток misc) | `…_says_how_many` проверяет `NotContain("INonTransactionalCommand")` |
| 11 (б): ключ «команда + метод + хост» | Ключ `(тип команды, метод, scheme://authority)`; в тексте — путь первого вызова за минуту | `The_warning_comes_once_a_minute_for_a_command_a_method_and_a_host_and_every_call_counts`: `charges/7`, `charges/8`, `refunds/9` одной команды — одно предупреждение, через 61 с — снова |
| 12: `lock_timeout` | README Koto.Infrastructure.EFCore и Koto.EventSourcing.Marten, одна оговорка после абзаца о `LockAsync`: таймаут только внутри `LockAsync`, другим командам Koto его не ставит; таймаут в строке подключения действовал бы на всё, что ходит по ней (миграции, таблицы Wolverine), и не мерился. Рецепта (синтаксиса `Options=…`) нет | — |
| 13: строки EF при сбое коммита | README Koto.Infrastructure.EFCore, в абзаце о понижении строк EF: Koto пишет сбой коммита сам (одна строка `Error`, ответ 500); строки EF приглушаются уровнем категорий `Microsoft.EntityFrameworkCore.Update` и `Microsoft.EntityFrameworkCore.Database.Command` в настройке логов сервиса | — |

Тексты 1102 теперь (до/после для руководства миграции — в «Ломающие изменения» выше, обновлены):

| Попытка | Текст |
|---|---|
| были вызовы | `X held its transaction for 812 ms, longer than 500 ms; HTTP calls through IHttpClientFactory inside it: 2. Its database connection was busy all that time: a call to another system belongs before or after the command` |
| не было | `X held its transaction for 812 ms, longer than 500 ms, and made no HTTP calls through IHttpClientFactory: the command waited for rows or ran long queries` |
| датчика нет | `X held its transaction for 812 ms, longer than 500 ms: its database connection was busy all that time. HTTP calls are not counted in this service (AddKotoObservability counts those through IHttpClientFactory), so the cause is not known: a call to another system inside the command, a wait for rows or a long query` |

Чужие файлы в этом шаге: `TransactionBehavior.cs` (параметр конструктора `OutgoingCallsWatched?`, третий шаблон 1102),
README Koto.Infrastructure.EFCore и Koto.EventSourcing.Marten (по одной оговорке, пункты 12 и 13).

Развилки:

1. **Второй текст по-прежнему утверждает причину.** Решение 10 заменило начало («HTTP-вызовов через IHttpClientFactory
   не было»), хвост «the command waited for rows or ran long queries» оставлен как в B7. При SMTP или gRPC внутри
   команды он неверен. Варианты: (а) как сейчас; (б) хвост «…: no HTTP call held it; SMTP, gRPC and other clients are
   not counted». Рекомендую (а): B7 запретил смягчать, а SMTP в транзакции — редкость.
2. **Метод в ключе.** Команда, которая зовёт `GET` и `POST` одного хоста, даёт два предупреждения в минуту. Так по
   решению 11; отмечаю на случай, если имелся в виду ключ без метода.

## Проверки

- `dotnet build Koto.slnx --no-incremental`: 0 предупреждений, 0 ошибок.
- `dotnet test Koto.slnx`: **1189 зелёных** (1180 базы + 4 в `Koto.Application.Tests` + 5 в `Koto.Observability.Tests`), 1 пропущен (как на базе), 0 упавших.
- `python3 scripts/sync-snippets.py --check`: «out of date: nothing».
- `python3 scripts/check-skill-names.py`: **падает и на базе `22a0821`** — `FakeRepository`,
  `FakeIntegrationEventPublisher` в `skills/koto/references/dotnet-service.md:46` и `workflow.md:31`, в `src` их нет
  (убраны потоком testing-map, скилл не обновлён). Скилл — файл интегратора, не правил.
- Решения 5 (`b55075a` + этот шаг): сборка `--no-incremental` 0 предупреждений; `dotnet test Koto.slnx` — **1292 зелёных**
  (1291 базы + 1 новый в `Koto.Application.Tests`; тест троттлинга в `Koto.Observability.Tests` переписан под новый
  ключ), 1 пропущен, 0 упавших; `sync-snippets --check` чисто; `check-skill-names.py` падает как на базе (`FakeRepository`
  в скилле).
