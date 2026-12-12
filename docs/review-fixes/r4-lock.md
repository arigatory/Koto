# Раунд 4, поток lock: блокировка агрегатов в порядке id (B4, B5, B6, (i))

Бриф: `/Users/ivan/source/koto/docs/koto-review-2026-12/fix4-briefs/lock.md`, решения B4–B6 в `owner-decisions-4.md`, замеры
прошлого шага — `docs/review-fixes/r4-contention.md`. Ветка `fix/rv4-lock` от `fix/review-2026-12` (`22a0821`).

Итог:

- **`LockAsync` в портах** `IRepository<,>` и `IEventSourcedRepository<,>`, реализация по умолчанию бросает понятное
  `NotSupportedException`. Реализации: `Repository<,>` EF (только PostgreSQL), `MartenEventSourcedRepository`,
  `InMemoryRepository` Koto.Testing (настоящая блокировка). Три датчика-исключения во всех трёх.
- **(i) включён по умолчанию** в виде `SET LOCAL lock_timeout = '2s'` в той же команде, что и `SELECT … FOR UPDATE`, —
  ни одного лишнего обращения к базе. На 50 и 200 параллельных отказов не появилось (0 из 12 000 переводов).
- **`TransactionBehavior`:** попыток по умолчанию 5; `55P03` — конфликт; сдавшаяся команда пишет одну строку `Warning`
  (событие 1104) с подсказкой `LockAsync`.
- **Тесты:** 2000 встречных переводов с `LockAsync` — 0 конфликтов на EF и на Marten (ровно 2000 запусков хендлера); те же
  переводы на двойнике в памяти — 0 конфликтов, без блокировки — повторы, как в базе.

## 1. API (B4)

```csharp
public interface IRepository<TAgg, TId> …
{
    …
    Task LockAsync(IEnumerable<TId> ids, CancellationToken ct = default) =>
        throw new NotSupportedException(/* "{Type} does not implement LockAsync. Koto's repositories do: … " */);
}
// IEventSourcedRepository<TAgg, TId> — то же самое.
```

Вызов: `await accounts.LockAsync([command.From, command.To], ct);` первой строкой хендлера, до чтения. Порядок id в вызове
не важен, дубликаты убираются, пустой список ничего не делает (и вызовом не считается), id без строки ничего не
блокирует.

| реализация | что делает |
|---|---|
| `Repository<TAgg, TId>` (EF) | одна команда `SET LOCAL lock_timeout = '2s'; SELECT 1 FROM "<table>" WHERE "<key>" IN (@p0, …) ORDER BY "<key>" FOR UPDATE`; таблица, схема, столбец ключа и конвертер strongly-typed id берутся из модели |
| `MartenEventSourcedRepository` | одна команда на `session.Connection`: `SET LOCAL lock_timeout = '2s'; SELECT id FROM <schema>.mt_streams WHERE id = ANY(@ids) ORDER BY id FOR UPDATE` |
| `InMemoryRepository` | семафор на агрегат в `InMemoryStore`, захват в стабильном порядке, ожидание до 2 с, затем `DBConcurrencyException` (повтор, как `55P03`); коммит, меняющий агрегат, заблокированный другой единицей работы, ждёт его, как `UPDATE` ждёт заблокированную строку; блокировки отпускаются коммитом, откатом и `Dispose` единицы работы (конец scope) |

Три датчика — `InvalidOperationException` с объяснением и тем, что делать:

1. **Вне транзакции команды.** EF — `Database.CurrentTransaction is null`; Marten и память — единица работы не открывала
   транзакцию (`BeginTransactionAsync`). «a lock lasts until the transaction ends, and without one it would end with the
   statement. Call it in the handler of a command».
2. **Агрегат уже прочитан в этой единице работы.** EF — `Set<TAgg>().Local.FindEntry(id)`; Marten — трекер запоминает
   прочитанные и застейдженные потоки транзакции; память — агрегат в `_tracked`. «its version was read before the lock,
   so the lock would not protect it. Lock first, then read». Замечание: EF и память не очищают трекер после *успешного*
   коммита, поэтому вторая команда в том же scope, которая блокирует агрегат, прочитанный первой, тоже получит этот отказ.
   Это правильно: `FindAsync` вернул бы ей старый экземпляр из трекера, прочитанный до блокировки.
3. **Второй вызов в той же транзакции.** EF — `KotoDbContext.LockedIn` (internal) сравнивается с текущей транзакцией
   (повтор команды — новая транзакция, блокирует заново); Marten и память — флаг, сбрасываемый в начале транзакции.
   «put every id into one call at the start of the handler».

**B5.** EF на провайдере, отличном от `Npgsql.EntityFrameworkCore.PostgreSQL`, — `NotSupportedException`: «LockAsync locks
rows with SELECT … FOR UPDATE of PostgreSQL, and Account is stored through Microsoft.EntityFrameworkCore.Sqlite. On another
database lock the rows yourself …» (тест на SQLite). Агрегат без таблицы или с составным ключом — `NotSupportedException`.

## 2. (i) `lock_timeout`: где ставить и почему (замер ниже)

Варианты «без лишнего обращения к базе на каждую команду»:

- **`SET LOCAL` при `BEGIN`.** Npgsql не отправляет `BEGIN` сразу: он приклеивается к следующей команде
  (`NpgsqlTransaction`, prepended message). Сейчас `BEGIN` едет вместе с первым запросом хендлера; `SET LOCAL`,
  выполненный в `BeginTransactionAsync`, сам станет этой «следующей командой» и добавит **одно обращение на каждую
  команду**. Отклонено.
- **Параметр соединения** (`Options=-c lock_timeout=2000`, стартовый параметр физического соединения) — ноль обращений,
  но: строку подключения EF задаёт приложение (`UseNpgsql(...)`), Koto её не видит; таймаут действовал бы на всё
  соединение — миграции и `pg_advisory_lock` Marten/Wolverine при старте нескольких реплик, опрос outbox Wolverine.
  Отклонено как вмешательство в чужое.
- **Выбрано: `SET LOCAL` в той же команде, что `SELECT … FOR UPDATE` внутри `LockAsync`.** Ноль лишних обращений
  (один round trip, как и без таймаута). Ограничивает ровно то ожидание, которое вводит (ii) и которое без таймаута
  длилось бы до `CommandTimeout` (30 с), и действует до конца транзакции (последующие `UPDATE` той же команды тоже ждут
  не дольше 2 с). Команды без `LockAsync` не меняются: их ожидание кончается конфликтом при коммите держателя строки,
  цикл разрывает `deadlock_timeout` (1 с < 2 с), так что (i) в 2 с им почти ничего не дал бы — см. развилку 1.

Значение — 2 с, константой в каждой реализации (настройки нет: «ничего лишнего»; см. развилку 2).

## 3. Замер (ii)+(i) на probe4-transfer

Проба скопирована как есть, пакеты из этой ветки (`0.5.0-rv4lock.1`, изолированный кэш NuGet); в хендлер добавлена одна
строка `LockAsync` под переключателем. Варианты: **base** — без блокировки; **lock** — (ii) без таймаута (тот же
`SELECT … FOR UPDATE` руками в репозитории пробы); **lock-lt2s** — `LockAsync` Koto, (ii)+(i). Везде
`maxAttempts` 5 (новое значение). 40 счетов, 2000 переводов, 3 seed на конфигурацию, Postgres 17 в Docker, свежая
база на прогон. Сырые данные, скрипт и изменения пробы — `docs/review-fixes/r4-lock-data/`.

Стенд при 200: первая серия дала `53300 too many clients` во всех вариантах (пул приложения 100 + пулы Wolverine больше
`max_connections` 100). Повторено с `max_connections=400` и `Maximum Pool Size=200`; в таблице — повтор, строк `53300`
в логах 0.

Колонки как в r4-contention; значения — медиана по 3 прогонам, «закоммичено», «409», «55P03» — по прогонам.

| парал. | вариант | закоммичено | 409 | 500 | повторов | дедлоков | 55P03 | пер./с | p50 | p95 | p99 мс | сумма |
|---|---|---|---|---|---|---|---|---|---|---|---|---|
| 50 | base | 856 / 886 / 873 | 73 / 45 / 60 | 0 | 1375 | 14 | 0 | 324 | 9 | 1086 | 1739 | OK |
| 50 | lock | 964 / 977 / 971 | 0 | 0 | 0 | 0 | 0 | 814 | 22 | 279 | 519 | OK |
| 50 | **lock-lt2s** | 965 / 981 / 973 | **0** | 0 | 0 | 0 | **0** | 760 | 25 | 293 | 584 | OK |
| 200 | base | 615 / 615 / 679 | 257 / 164 / 162 | 163 / 216 / 166 | 3017 | 672 | 0 | 8 | 13 139 | 54 864 | 59 041 | OK |
| 200 | lock | 967 / 966 / 956 | 0 | 0 | 0 | 0 | 0 | 659 | 29 | 1399 | 1808 | OK |
| 200 | **lock-lt2s** | 963 / 971 / 963 | **0** | **0** | 0 | 0 | **0** | 625 | 33 | 1228 | 1754 | OK |

- **(ii)+(i): отказов нет.** 0 × 409, 0 × 500, 0 повторов, 0 дедлоков, 0 таймаутов блокировки во всех 6 прогонах; у каждого
  перевода одна попытка (`{"1":2000}`). Остальное до 2000 — честные отказы `frozen` / `not-enough-points`. Сумма
  балансов сходится, дублей дебета и кредита нет во всех 18 прогонах. Поэтому (i) включён.
- (i) против (ii) без таймаута — разница в шуме стенда (пропускная способность 625–760 против 659–814 пер./с, p99 в пределах
  разброса): при 200 параллельных самое долгое ожидание блокировки не дошло до 2 с. p99 1,7–1,8 с при 200 — это очередь
  к 40 горячим счетам, не таймаут.
- **base при 200 разваливается:** 600+ дедлоков на прогон, 8 пер./с, 160–260 × 409 и 160–220 × 500 —
  `Npgsql TimeoutException` (`CommandTimeout` 30 с, команды стояли в очереди к строкам), p95 ≈ 55 с. Там же видно, зачем
  B6: при 5 попытках сдавшихся 409 меньше, чем 500 от таймаутов — повторы лишь добавляют нагрузку.

## 4. B6: `TransactionBehavior`

- `MaxAttempts` по умолчанию **5** (`TransactionBehaviorOptions`, `AddTransactionBehavior(maxAttempts = 5, …)`).
- `55P03` (`lock_not_available`: `lock_timeout`, `NOWAIT`) — `Conflict.Concurrency`: повтор, затем `general.aggregate.conflict`.
- Сдавшаяся команда — новое событие **1104**, `Warning`, без стека, один раз на запрос:

```text
warn: Koto.Application.TransactionBehavior[1104]
      SendPointsCommand lost the race 5 times (changed by another command) and gave up: it answers general.aggregate.conflict.
      If it changes aggregates that other commands change at the same time, lock them before reading them: await
      repository.LockAsync([first, second], ct) at the start of the handler takes their rows in the order of their ids, so
      the commands wait in turn instead of conflicting
```

  После таймаута блокировки (`lock timeout`) подсказка другая — «It waited for rows other commands had locked, and they
  held them too long: look for a slow command over the same aggregates» (`LockAsync` уже был); после `23505` —
  только «it answers general.aggregate.already-exists». Текст 1102 не трогал (его меняет поток http-sensor, B7).

## 5. Тесты

| где | что |
|---|---|
| `Koto.Application.Tests/TransactionConflictTests` | `55P03` — конфликт (теория 40001/40P01/55P03); по умолчанию 5 попыток; строка 1104 с `LockAsync`; после таймаута — без `LockAsync(`; после `23505` — без подсказки |
| `Koto.Infrastructure.EFCore.Tests/Consistency/LockTests` (Postgres) | 2000 встречных переводов между 4 счетами, 32 параллельно, с `LockAsync` — все успешны, ровно 2000 запусков хендлера, сумма сходится; контроль без блокировки — повторы есть; блокировка ждёт держателя; ждёт не дольше 2 с и падает с `55P03` (1,8–4 с); три датчика; повтор после отката блокирует снова; SQLite — `NotSupportedException`; рукописный репозиторий — понятное `NotSupportedException` |
| `Koto.EventSourcing.Marten.Tests/LockTests` (Postgres) | 2000 встречных платежей между 6 кассами через синхронные обработчики событий (`CreditThePayee`, `WriteTheJournal`) — все успешны, 2000 запусков, сумма сходится; таймаут `55P03`; три датчика; повтор блокирует снова |
| `Koto.Testing.Tests/InMemoryLockTests` | 2000 встречных переводов на двойнике — 0 конфликтов; без блокировки — повторы, как в базе; ожидание держателя; таймаут 2 с → `DBConcurrencyException`; писатель без блокировки ждёт её и затем получает конфликт, как `UPDATE`; три датчика; откат и конец scope отпускают блокировки |

Поправлены под новое поведение: `LostRaceLoggingTests.A_lock_timeout_…` (`55P03` теперь 409, а не исключение),
`TransactionDurationTests.A_slow_attempt_…` (рядом с 1103 теперь и 1104).

Проверки: `dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок; `dotnet test Koto.slnx` — все проекты зелёные (1 пропущен,
как было); `python3 scripts/sync-snippets.py --check` — чисто. `python3 scripts/check-skill-names.py` падает **и на базе
`22a0821`**: в скилле остались `FakeRepository` / `FakeIntegrationEventPublisher` (`skills/koto/references/dotnet-service.md:46`,
`workflow.md:31`) — файлы интегратора, не трогал.

## Ломающие изменения

**Default number of attempts.** Before: `AddTransactionBehavior()` ran a command up to 3 times. After: up to 5. Keep the
old behavior with `AddTransactionBehavior(maxAttempts: 3)`.

**A lock timeout is a conflict.** Before: SQLSTATE `55P03` (`lock_timeout`, `NOWAIT`) escaped `TransactionBehavior` as an
exception (500). After: it is a lost race — the command is repeated and then answered with `general.aggregate.conflict`
(409).

**A command that gave up is logged.** New `TransactionBehavior[1104]` at `Warning` once per request when the attempts run
out. Filter it out if you alert on every warning.

**`LockAsync` on the repository ports.** New member with a default implementation, so hand-written repositories still
compile:

```csharp
// before: a transfer lost races under load and deadlocked against the opposite transfer
var sender = await accounts.GetByIdAsync(command.From, ct);

// after
await accounts.LockAsync([command.From, command.To], ct);
var sender = await accounts.GetByIdAsync(command.From, ct);
```

A hand-written `IRepository<,>` / `IEventSourcedRepository<,>` throws `NotSupportedException` from `LockAsync` until it
implements it (or derives from Koto's repository).

**`InMemoryUnitOfWork`** implements `IDisposable` (releases its locks) and tracks its transaction:
`BeginTransactionAsync` is no longer a no-op for `LockAsync`.

## Что поменять в скилле

Не трогал. Тексты (англ.), в «Concurrency and repeated commands» и рецепт «A rule over two aggregates»:

> **The price of a rule over two aggregates.** A command that changes two aggregates holds both rows until it commits.
> When other commands change the same aggregates at the same time, they queue on the hot rows: without a lock every wait
> ends as a write conflict and a repeat, and opposite changes (A→B and B→A) deadlock. In probe4-transfer (40 accounts,
> 2000 transfers) 2–4 % of transfers answered 409 at 50 requests at once, and at 200 the service collapsed: 600 deadlocks,
> 8 transfers a second, p95 55 s, timeouts. Before you take the rule ask: can the invariant live in one aggregate? Can the
> second change happen after the commit (an integration event)? If neither, lock.

> **Lock first.** `await accounts.LockAsync([command.From, command.To], ct);` — the first line of the handler, before
> reading either aggregate. It locks their rows in the order of their ids until the command commits, so the commands wait
> in turn: the same probe had 0 conflicts, 0 repeats, 0 deadlocks at 50 and at 200 requests at once, 2–3× the throughput at 50 (at 200 the service without the lock collapsed).
> One call per command, with every id; never after `GetByIdAsync` of the same aggregate (Koto throws: the version was
> already read). A lock waits at most 2 s, then the attempt is repeated. EF Core on PostgreSQL, Marten, and
> `InMemoryRepository` (it really locks, so a concurrent test shows what the database would). A command over one aggregate
> does not need it.

> **The second id is known only after reading the first** (the recipient is stored in the sender). Do not load the first
> aggregate to find it: read the id alone with a query that tracks nothing — a method of your repository such as
> `db.Accounts.Where(a => a.Id == from).Select(a => a.LinkedAccount).SingleAsync(ct)` — then `LockAsync([from, linked])`,
> then load both. If that reference can change, compare it after loading; if it differs, another command changed it between
> the read and the lock: `throw new DBConcurrencyException(…)` and the command is repeated. If the second aggregate is
> found by a domain event handler, move the lookup into the command the same way, or make the second change an
> integration event.

> `maxAttempts` defaults to 5. Do not raise it for a hot pair of aggregates — lock them: every repeat adds load to a
> database that is already busy. A command that gave up logs `TransactionBehavior[1104]` and says what helps.

Чеклист миграции: «`AddTransactionBehavior()` now repeats up to 5 times; `55P03` is a 409; commands over two hot
aggregates call `LockAsync` first».

## Развилки

1. **(i) только внутри `LockAsync`, а не для каждой команды.** Обоснование — раздел 2. Если нужен таймаут для всех
   команд, единственный вариант без лишнего обращения — параметр соединения, который задаёт приложение в своей строке
   подключения (`Options=-c lock_timeout=2000`); можно описать это в README как рецепт, без кода в библиотеке. Не делал.
2. **Значение 2 с — константа** в трёх реализациях, без настройки. Если понадобится настройка — параметр
   `AddTransactionBehavior(lockTimeout: …)` и чтение `TransactionBehaviorOptions` репозиториями (меняет их конструкторы).
3. **Порядок id в двойнике** — по строке `Type.FullName + id.ToString()`; в базе — по значению ключа. Важна только
   согласованность внутри одного хранилища, на результат тестов это не влияет.
4. **Датчик «уже прочитан» после успешного коммита в том же scope** (EF и память не чистят трекер после коммита) —
   см. раздел 1, п. 2. Оставил отказ: иначе вторая команда работала бы со старым экземпляром.
5. **Блокировка из обработчика доменного события** не запрещена, но бесполезна, если команда уже прочитала агрегаты
   (сработает датчик 2) или уже заблокировала (датчик 3). Отдельного датчика «вызов во время коммита» нет: три датчика из
   B4 покрывают реальные случаи.
6. **Анализатор/стартовая проверка «команда меняет два агрегата и не блокирует»** — не делал (не в брифе; см. r4-contention, 4.2).

## Чужие файлы

Не трогал `skills/koto/**`, `docs/migrations/**`, `PLAN.md`, `CLAUDE.md`, `src/Directory.Build.props`. Правлены README своих
пакетов: `Koto.Application` (5 попыток, `55P03`, 1104, раздел «Locking two aggregates», «Upgrading»), `Koto.Infrastructure.EFCore`,
`Koto.EventSourcing.Marten`, `Koto.Testing` (по абзацу о `LockAsync`). Тексты для `PackageReleaseNotes` и миграции —
раздел «Ломающие изменения».

## Что удалено

Ничего: код `src` (`*.cs`) +381 / −12 строк — `LockAsync` в двух портах и трёх реализациях, датчики, строка 1104. Ветка
`scratch/rv4-contention-proto` (`IAggregateLocks`) остаётся прототипом и не вливается: вместо отдельного порта — метод
репозитория (B4 (б)).
