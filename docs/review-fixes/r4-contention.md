# Раунд 4, поток contention: дедлоки и конфликты под нагрузкой (замеры для выбора владельца)

Бриф: `/Users/ivan/source/koto/docs/koto-review-2026-12/fix4-briefs/contention.md`, решение владельца 6
(`owner-decisions-3.md`). Ветка `fix/rv4-contention` от `fix/review-2026-12` (`f4ab684`). Прототипы — в отдельной ветке
`scratch/rv4-contention-proto` (`1a89bcc`, `1bed091`; worktree был в scratchpad). **В библиотеку прототипы не внесены.**

Итог в двух строках:

- **Примитив «заблокировать агрегаты в порядке id» (ii)** убирает и дедлоки, и конфликты целиком: 0 сдавшихся при любом
  `maxAttempts`, 0 повторов, 0 дедлоков. Пропускная способность в 3–5 раз выше базы, p99 ≈ 0,6 с против 3 с.
- **`SET LOCAL lock_timeout` (i)** убирает дедлоки и хвост задержки (p99 в 3–5 раз меньше, пропускная способность в 2–4
  раза выше), но **долю сдавшихся не снижает**: ожидание, прерванное по таймауту, — тот же конфликт и тот же повтор.
  Это средство от задержки, не от 409.

## 1. Как мерил

Проба `review4/probes/probe4-transfer` скопирована как есть (перевод баллов: `Account.Send` → синхронный
`CreditTheRecipient` зачисляет получателю в той же транзакции; EF Core на Postgres 17, durable outbox, подписчик в
процессе). 40 счетов по 100 баллов, 8 заморожены, 2000 переводов по 1–60 баллов между случайными счетами (встречные
потоки A→B и B→A есть в каждом прогоне), 50 и 10 параллельных HTTP-запросов. Postgres 17 в Docker (`deadlock_timeout` 1 с
по умолчанию), API в Release на macOS, свежая база на каждый прогон.

Пакеты Koto собраны из `scratch/rv4-contention-proto` (версия `0.5.0-proto.1`, изолированный кэш NuGet):

- **base** — библиотека как сейчас (`f4ab684`);
- **ltN** — `SET LOCAL lock_timeout = 'N ms'` сразу после `BEGIN` в `EfCoreUnitOfWork.BeginTransactionAsync`, а
  `TransactionBehavior` считает `55P03` конфликтом (повтор, затем 409). N = 50, 200, 500 мс;
- **lock** — первой строкой хендлера `await locks.LockAsync<Account, AccountId>([from, to])`: один
  `SELECT 1 FROM "Accounts" WHERE "Id" IN (…) ORDER BY "Id" FOR UPDATE`, затем как обычно.

Каждая комбинация × `maxAttempts` 3, 5, 10. При 50 параллельных — 3 seed (у `lock` при 3 и 10 ещё по 2 повтора: первые
прогоны `lock m10` дали 192/210 пер./с, повторы 807/585 — это шум стенда, не эффект), при 10 параллельных — 2 seed.
Всего 79 прогонов. Сырые данные: `docs/review-fixes/r4-contention-data/results.tsv`, скрипты там же (`bench.sh`,
`summarize.py`, `agg.py`).

Колонки: «сдались» — ответы `general.aggregate.conflict` из 2000; «повторов» — `koto.conflicts{retried}`; «дедлоков» —
`deadlock detected` в логе Postgres; «55P03» — `canceling statement due to lock timeout` там же; пер./с — все 2000 запросов
за время серии; p50/p95/p99 — время ответа HTTP. Повторы, дедлоки, пер./с и задержки — медиана по прогонам, «сдались» —
среднее и разброс. Сумма балансов 4000 = 4000, дублей дебета и кредита 0, «дебет без кредита» 0 — **во всех 79 прогонах**.

## 2. Таблица

| параллельно | вариант | maxAttempts | прогонов | сдались 409, % (мин–макс) | повторов | дедлоков | 55P03 | пер./с | p50 | p95 | p99 мс | сумма |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 50 | base | 3 | 3 | 15.2 (12.8–18.4) | 1265 | 33 | 0 | 157 | 14 | 1989 | 3079 | OK |
| 50 | base | 5 | 3 | 3.5 (2.4–5.1) | 1368 | 29 | 0 | 315 | 8 | 1089 | 3130 | OK |
| 50 | base | 10 | 3 | 0.2 (0.1–0.5) | 1557 | 32 | 0 | 185 | 10 | 1925 | 3236 | OK |
| 50 | lt50 | 3 | 3 | 17.9 (14.4–22.4) | 1343 | 0 | 111 | 708 | 38 | 197 | 550 | OK |
| 50 | lt50 | 5 | 3 | 5.7 (3.6–7.0) | 1832 | 0 | 145 | 518 | 29 | 359 | 666 | OK |
| 50 | lt50 | 10 | 3 | 0.7 (0.3–1.2) | 2115 | 0 | 157 | 445 | 32 | 474 | 988 | OK |
| 50 | lt200 | 3 | 3 | 16.2 (14.9–17.6) | 1320 | 0 | 75 | 548 | 23 | 338 | 748 | OK |
| 50 | lt200 | 5 | 3 | 5.1 (4.2–6.3) | 1600 | 0 | 141 | 455 | 19 | 549 | 881 | OK |
| 50 | lt200 | 10 | 3 | 0.4 (0.2–0.8) | 1714 | 0 | 73 | 458 | 23 | 497 | 986 | OK |
| 50 | lt500 | 3 | 3 | 14.8 (13.9–16.8) | 1307 | 0 | 67 | 369 | 21 | 595 | 1070 | OK |
| 50 | lt500 | 5 | 3 | 4.8 (4.5–5.2) | 1544 | 0 | 99 | 338 | 19 | 719 | 1184 | OK |
| 50 | lt500 | 10 | 3 | 0.4 (0.2–0.6) | 1822 | 0 | 78 | 308 | 18 | 745 | 1711 | OK |
| 50 | lock | 3 | 5 | 0.0 (0.0–0.0) | 0 | 0 | 0 | 717 | 26 | 301 | 599 | OK |
| 50 | lock | 5 | 3 | 0.0 (0.0–0.0) | 0 | 0 | 0 | 782 | 21 | 271 | 557 | OK |
| 50 | lock | 10 | 5 | 0.0 (0.0–0.0) | 0 | 0 | 0 | 585 | 34 | 348 | 756 | OK |
| 10 | base | 3 | 2 | 2.6 (2.6–2.6) | 513 | 3 | 0 | 244 | 14 | 110 | 920 | OK |
| 10 | base | 5 | 2 | 0.2 (0.1–0.2) | 471 | 2 | 0 | 388 | 8 | 78 | 586 | OK |
| 10 | base | 10 | 2 | 0.0 (0.0–0.0) | 446 | 2 | 0 | 398 | 6 | 66 | 786 | OK |
| 10 | lt50 | 3 | 2 | 2.1 (1.9–2.2) | 500 | 0 | 5 | 387 | 14 | 94 | 164 | OK |
| 10 | lt50 | 5 | 2 | 0.5 (0.3–0.6) | 565 | 0 | 14 | 342 | 12 | 103 | 250 | OK |
| 10 | lt50 | 10 | 2 | 0.0 (0.0–0.0) | 434 | 0 | 4 | 636 | 6 | 51 | 164 | OK |
| 10 | lt200 | 3 | 2 | 2.3 (2.2–2.4) | 499 | 0 | 5 | 374 | 12 | 94 | 202 | OK |
| 10 | lt200 | 5 | 2 | 0.2 (0.2–0.2) | 528 | 0 | 6 | 321 | 12 | 114 | 298 | OK |
| 10 | lt200 | 10 | 2 | 0.0 (0.0–0.0) | 456 | 0 | 8 | 468 | 8 | 79 | 242 | OK |
| 10 | lt500 | 3 | 2 | 1.9 (1.9–2.0) | 460 | 0 | 6 | 369 | 11 | 84 | 485 | OK |
| 10 | lt500 | 5 | 2 | 0.3 (0.1–0.4) | 487 | 0 | 5 | 470 | 8 | 70 | 312 | OK |
| 10 | lt500 | 10 | 2 | 0.0 (0.0–0.0) | 493 | 0 | 6 | 356 | 10 | 92 | 528 | OK |
| 10 | lock | 3 | 2 | 0.0 (0.0–0.0) | 0 | 0 | 0 | 676 | 11 | 36 | 88 | OK |
| 10 | lock | 5 | 2 | 0.0 (0.0–0.0) | 0 | 0 | 0 | 547 | 16 | 52 | 88 | OK |
| 10 | lock | 10 | 2 | 0.0 (0.0–0.0) | 0 | 0 | 0 | 458 | 15 | 62 | 132 | OK |

Закоммичено переводов (среднее при 50 параллельных, из 2000; остальное — честные отказы `frozen`/`not-enough-points` и 409):

| maxAttempts | base | lt50 | lt200 | lt500 | lock |
|---|---|---|---|---|---|
| 3 | 667 | 628 | 646 | 682 | **978** |
| 5 | 843 | 817 | 811 | 826 | **962** |
| 10 | 903 | 898 | 910 | 917 | **958** |

Шум стенда большой: пропускная способность одной и той же конфигурации гуляет в 1,5–2 раза (base m3: 105–186 пер./с,
lock m3: 402–801). Выводы ниже держатся на разнице, которая больше этого разброса.

## 3. Что видно

1. **База воспроизводит пробу.** m3 при 50 параллельных: сдались 12,8–18,4 % (в пробе 11–13 %), 27–55 дедлоков на
   прогон, p95 ≈ 2 с, p99 ≈ 3 с. При m10 сдаются 0,1–0,5 %, но дедлоки и хвост остаются: p99 3,2 с, пропускная
   способность 164–283 пер./с. При 10 параллельных m3 — 2,6 %, m5 — 0,2 %, m10 — 0.
2. **Большая часть конфликтов — не дедлоки, а `xmin`.** При ~1300 повторах на прогон дедлоков только 30–40. Под READ
   COMMITTED `UPDATE … WHERE xmin = @old` ждёт блокировку строки, а когда первая транзакция коммитит, не находит строку
   (0 строк → `DbUpdateConcurrencyException`). Любое ожидание очереди к горячей строке кончается конфликтом и повтором.
   Поэтому `lock_timeout` не помогает с долей 409: он только раньше обрывает ожидание, которое и так кончилось бы
   конфликтом.
3. **`lock_timeout`.** Дедлоков 0 (таймаут меньше `deadlock_timeout`, транзакция уходит раньше, чем Postgres начнёт
   искать цикл). p99 падает с ~3 с до 0,55–1,1 с, пропускная способность растёт до 340–710 пер./с. Доля сдавшихся та же
   или выше: при 50 мс — 17,9 % (m3), 5,7 % (m5), 0,7 % (m10), против 15,2 / 3,5 / 0,2 % у базы. Короткий таймаут даёт
   больше повторов (2115 против 1557 при m10). Из трёх значений лучше остальных 200 мс: хвост почти как у 50 мс, доля
   сдавшихся как у базы. 500 мс — хвост заметно хуже (p99 1,1–1,7 с). При 10 параллельных разница с базой мала, главное —
   p99 0,16–0,5 с против 0,6–0,9 с.
4. **Блокировка в порядке id.** 0 конфликтов, 0 повторов, 0 дедлоков во всех 23 прогонах, у каждого перевода ровно одна
   попытка (`{"1":2000}`). Закоммичено 958–978 из 2000 — всё, что не отказано по смыслу. Пропускная способность 585–782
   пер./с при 50 параллельных (база 157–315), p95 0,27–0,35 с, p99 0,56–0,76 с. При 10 параллельных p99 88–132 мс (база
   586–920). `maxAttempts` на этот вариант не влияет: повторять нечего.
   Почему работает: блокировка берётся до чтения, поэтому хендлер читает уже закоммиченное состояние и никто не изменит
   строку до его коммита — токен `xmin` не расходится; порядок id одинаков у всех транзакций — цикла ожидания нет.
5. **Marten (прототип, тест `LockPrimitiveProtoTests` в scratch-ветке).** 400 переводов между 4 event-sourced кассами
   (`Till`, синхронный `CreditThePayee` в той же транзакции), 20 параллельно, `maxAttempts: 3`: без блокировки сдались
   **194 из 400 за 21,3 с**, с `SELECT id FROM mt_streams WHERE id = ANY(@ids) ORDER BY id FOR UPDATE` в начале хендлера —
   **0 из 400 за 2,3 с**. Один прогон, но разница на порядок.

## 4. Предложения (выбор владельца)

### 4.1 `maxAttempts` по умолчанию

Не менял (бриф). По замерам: **10**. При 50 параллельных 3 → 15,2 %, 5 → 3,5 %, 10 → 0,2 % сдавшихся; при 10
параллельных 3 → 2,6 %, 5 → 0,2 %, 10 → 0. Цена 10: команда, которая проигрывает всегда, отвечает 409 позже (до
~10 × 25 × 10 / 2 ≈ 1,4 с одних пауз jitter плюс сами попытки); на хвост в замерах это не повлияло (p99 базы m10 ≈ m3).
Если выбран примитив (ii), число попыток для таких команд перестаёт иметь значение, а для команд одного агрегата хватает
и 5.

### 4.2 (i) `lock_timeout` или (ii) блокировка в порядке id

Рекомендую **(ii)**: только он убирает и 409, и дедлоки, и хвост. (i) стоит взять дополнительно только как защиту от
долгого ожидания (например, 1–2 с, больше `deadlock_timeout` не нужно), но не как средство от конфликтов.

Что надо решить, если (ii):

- **Где живёт метод.** Варианты: (а) отдельный порт `IAggregateLocks.LockAsync<TAgg, TId>(ids)` (так в прототипе, не
  трогает реализации `IRepository`); (б) метод репозитория `accounts.LockAsync([from, to], ct)` — читается как
  спецификация («заблокировать эти счета»), но его должны реализовать `Repository<,>`, `MartenEventSourcedRepository`,
  `InMemoryRepository` Koto.Testing и рукописные репозитории; (в) загрузка с блокировкой
  `accounts.GetForUpdateAsync([from, to])`, возвращает агрегаты — один вызов вместо двух, но для EF это `FromSql … FOR
  UPDATE` с `Include` целого агрегата (owned-типы, AutoInclude), это сложнее. Моя рекомендация — (б).
- **SQL зависит от провайдера.** `FOR UPDATE` — Postgres (EF-прототип строит SQL из модели: таблица, схема, столбец
  ключа, конвертер strongly-typed id). На SQL Server это `WITH (UPDLOCK, ROWLOCK)`; на SQLite блокировок строк нет.
  Варианты: только Postgres с понятным исключением для других провайдеров, или реализации по провайдерам.
- **Блокировка без таймаута ждёт сколько угодно** (до `CommandTimeout`, 30 с). Вместе с (i) ожидание ограничено.
- **Что делать агенту, если второй агрегат неизвестен до чтения первого** (получатель лежит в документе отправителя):
  блокировка в порядке id невозможна без лишнего чтения. Тогда — лишнее чтение id без блокировки, затем `LockAsync`, затем
  загрузка; или правило в одном агрегате; или интеграционное событие.
- **Тестовый двойник.** In-memory хранилище Koto.Testing: `LockAsync` — no-op (одна сцена — один поток) или настоящая
  блокировка по семафорам, чтобы конкурентный тест на двойнике вёл себя как база.
- **Стартовая проверка или анализатор** «команда меняет два агрегата одного типа и не блокирует их» — вероятно, лишнее:
  правило двух агрегатов обычно идёт через обработчик доменного события, и команда не видит второй id до события. В
  пробе id обоих счетов есть в команде, так бывает не всегда.

## 5. Что сделано сразу (`30a4d79`)

1. **Датчик.** `TransactionBehavior`: попытка дольше порога, кончившаяся проигранной гонкой за строку
   (`DBConcurrencyException`, `40P01`, `40001`, `55P03`, `23505`), пишет событие **1103** вместо 1102:
   `SendPointsCommand held its transaction for 674 ms, longer than 500 ms, and lost the race (changed by another command):
   it waited for a row lock. Commands that change the same aggregates at the same time wait for each other's rows; a
   deadlock costs the database's deadlock_timeout`. Тест `TransactionDurationTests.A_slow_attempt_that_lost_a_race_for_a_row_says_it_waited_for_the_row`
   (теория на 4 случая).
2. **`fail:` от EF.** `AddKotoEFCore` и `AddKotoEFCoreWithoutOutbox` подменяют логгеры EF Core (`ReplaceService`:
   `IRelationalCommandDiagnosticsLogger` и открытый `IDiagnosticsLogger<>`): строка с ошибкой уровня `Error` о
   проигранной гонке (`40001`, `40P01`, `55P03`, `DbUpdateConcurrencyException`) пишется на `Debug` без исключения.
   «Failed executing DbCommand» (`20102`) исключения не несёт, поэтому командный логгер узнаёт гонку в переопределённом
   `CommandError(Async)`. Любая другая ошибка БД остаётся `Error`. Типы одни на процесс, внутренний service provider EF
   по-прежнему общий (подмена `UseLoggerFactory` на экземпляр хоста дала бы `ManyServiceProvidersCreatedWarning` —
   исключение после 20 хостов). Тесты на Postgres `LostRaceLoggingTests`: настоящий `55P03` (`lock_timeout` + строка,
   удержанная другим соединением), настоящий `40001` (REPEATABLE READ + изменение строки между чтением и записью, ответ
   409), контроль — `42P01` остаётся `Error`. Без подмены первые два красные.
   Цена: `EF1001` — используются типы `…Diagnostics.Internal` EF Core (`DiagnosticsLogger<>`,
   `RelationalCommandDiagnosticsLogger`); при обновлении EF может сломаться сборка (не поведение молча). Подавлено в
   одном файле `LostRaceLogging.cs` с объяснением.
3. **README Application**: jitter между попытками (случайные 5–25 мс × номер проигравшей попытки), событие 1103, ссылка на
   понижение строк EF. **README Infrastructure.EFCore**: абзац о понижении строк EF.
4. **Проверка на пробе** (пакеты этой ветки, `0.5.0-rv4c.1`, base m3, 50 параллельных): строк `fail:` **0** (было 54 на
   прогон того же seed), медленных попыток 252: **196 → 1103** (170 «changed by another command», 26 «deadlock»),
   **56 → 1102**.

Сборка `dotnet build Koto.slnx` без предупреждений, `dotnet test Koto.slnx` — 1107 тестов, 1 пропущен (как было), все
зелёные; `sync-snippets --check` и `check-skill-names.py` чистые.

## Ломающие изменения

API не менялось. Поведение логов:

**Slow transaction warning.** Before: every attempt held longer than `slowTransaction` logged
`TransactionBehavior[1102]` ("… A call to another system belongs before or after the command …"). After: an attempt that
ended in a lost race for a row logs `TransactionBehavior[1103]` instead:

```text
warn: Koto.Application.TransactionBehavior[1103]
      PlaceOrderCommand held its transaction for 1008 ms, longer than 500 ms, and lost the race (deadlock): it waited
      for a row lock. Commands that change the same aggregates at the same time wait for each other's rows; …
```

An alert on event 1102 no longer fires for lock waits; add 1103 to it if you want to watch hot aggregates.

**EF Core errors on lost races.** Before: a deadlock, a serialization failure, a lock timeout or an optimistic conflict
also logged `fail: Microsoft.EntityFrameworkCore.Database.Command[20102]` and `fail: Microsoft.EntityFrameworkCore.Update[10000]`
with a stack trace. After (`AddKotoEFCore`, `AddKotoEFCoreWithoutOutbox`): the same lines at `Debug` without the
exception. Other database errors are unchanged. No code change is needed.

## Что поменять в скилле

Не трогал (интегратор). Предлагаемые тексты (англ., рядом с «Concurrency and repeated commands» и рецептом «A rule over
two aggregates»):

> A repeat waits a random 5–25 ms times the attempt number (jitter), so colliding requests do not meet again at once.

> **The price of a rule over two aggregates.** The command holds both rows until it commits. Under load the requests
> queue on the hot rows: each wait ends as a write conflict and a repeat, opposite transfers (A→B and B→A) deadlock,
> and a deadlock costs PostgreSQL's `deadlock_timeout` (1 s). In probe4-transfer (40 accounts, 50 requests at once) 15 %
> of transfers answered 409 with `maxAttempts: 3`, 0.2 % with 10, and p99 was 3 s either way. Before you take the rule:
> can the invariant live in one aggregate? Can the second change happen after the commit (an integration event, eventual
> consistency)? If neither, raise `maxAttempts` (10) and expect 409 under load: the client repeats with the same operation
> key, and the command refuses a repeat it already did (`TransferAlreadySent`).

> A slow-transaction warning `TransactionBehavior[1103]` ("it waited for a row lock") means hot aggregates, not a call
> to another system.

Если выбран примитив (ii) — абзац о `LockAsync` в том же рецепте вместо совета поднимать `maxAttempts`.

## Развилки

1. **(i) / (ii) / ничего**, форма API для (ii) — раздел 4.2.
2. **`maxAttempts` по умолчанию** — 10 по замерам (раздел 4.1); не менял.
3. **`55P03` как конфликт в `TransactionBehavior`.** Сейчас не классифицируется (часть варианта (i)): `lock_timeout`,
   заданный приложением, или `NOWAIT` даёт исключение и 500. Датчик и понижение логов EF его уже учитывают. Предлагаю
   классифицировать вместе с выбором (i) или (ii)+(i).
4. **Медленная успешная попытка** (ждала строку и всё же закоммитила; на пробе 56 из 252) по-прежнему пишет 1102 «A call
   to another system…». Отличить её от внешнего вызова без замера ожиданий нельзя. Вариант: смягчить текст 1102 до «…a call
   to another system inside the command, or a wait for rows other commands were changing». Не менял: текст 1102 правит
   поток, удаляющий `INonTransactionalCommand` (он там упомянут).
5. **`23505` в логах EF.** Нарушение уникальности Koto тоже повторяет (`general.aggregate.already-exists`), но строку EF
   я оставил `Error`: это может быть и ошибка в коде. Датчик 1103 его называет («the same key written by another command»).
6. **Уровень 1103** — `Warning`, как 1102: порог превышен, соединение пула было занято. Отдельный EventId позволяет
   фильтровать.
7. **Метрика числа попыток** (идея из пробы): `koto.attempts` есть только на спане; гистограмма по командам не сделана —
   не в брифе.

## Чужие файлы

Не трогал. `src/Koto.Application/README.md` и `src/Koto.Infrastructure.EFCore/README.md` правлены по брифу (jitter,
датчик, понижение строк EF).
