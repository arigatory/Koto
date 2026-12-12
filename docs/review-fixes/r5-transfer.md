# r5-transfer: один рецепт перевода, повтор отвечает успехом

## Сделано
- Перевод остался агрегатом `Transfer` с id от клиента; счета меняют обработчики `TransferMadeDomainEvent`,
  `LockAsync` по обоим счетам — первой строкой хендлера.
- Повтор: найденный под блокировкой перевод отвечает сам — `Transfer.AcceptRepeat(from, to, points)`: те же данные —
  `Result.Ok`, другие — `TransferAlreadyMadeDifferently` (`bonus.transfer.already-made-differently`, 409).
  `TransferAlreadyMade` удалён.
- Тесты перевода — в `Bonus.Tests/TransferTests.cs`; из `ScenarioTests.cs` и `TransferAndWithdrawalTests.cs` убраны
  (отдельный коммит).
- Приёмка: `load/transfer-kill.sh`, `load/transfer-twice.sh` (общая часть `transfer-common.sh`), клиент —
  `Bonus.Worker/Load/TransferAcceptance.cs`, подключён одной строкой в `Program.cs` (отдельный коммит).
- `docs/domain-map.md` примера перегенерирован тестом.
- По ревью: `InMemoryUnitOfWork` отвечает на повторный `Add` как PostgreSQL (23505), тесты —
  `tests/Koto.Testing.Tests/InMemoryDuplicateKeyTests.cs`.

## Критерии приёмки
| Критерий | Доказательство |
|---|---|
| 1. Один рецепт: `Transfer`, обработчики, `LockAsync` | `TransferPoints.cs`; без строки `LockAsync` красный `Two_copies_of_a_transfer_at_once_…` («found 3»: вторая копия не дождалась, команда повторилась) |
| 2. Те же данные — успех, другие — отказ своим кодом | `A_transfer_sent_again_is_answered_as_the_first_time_and_nothing_moves`, `The_id_of_a_transfer_cannot_be_used_for_another_one` (from, to, points), `One_id_for_two_transfers_between_other_accounts_at_once_makes_one_of_them`, `A_used_id_is_answered_before_the_new_data_is_judged`, `A_refused_transfer_is_not_kept_and_sending_it_again_judges_it_afresh` |
| 3. Тесты красные без своего правила | До исправления 5 красных (`already-made`). Мутации: без проверки повтора — 5 красных; `AcceptRepeat` принимает всё — 3 красных; без `LockAsync` — 1 красный. Правила «мало баллов», «заморожен», «нет счёта» зелёные |
| 4. Скрипты на Postgres, ненулевой выход | Дымовые: `transfer-twice.sh 40` → 80 успехов, 40 переводов, `OVERLAPPED 40 of 40`, 0 расхождений; `transfer-kill.sh 600 100` → `kill -9` после 111 из 600, все 600 повторены успешно, сумма 20000. Со старым поведением (отказ на повтор) `transfer-kill.sh` — 109 `MISMATCH`, выход 1 |
| 5. Метки и текст | ниже |

`dotnet build Koto.slnx` — 0 предупреждений; `dotnet test tests/Koto.Testing.Tests` — 168 зелёных, 1 пропущен; `scripts/test-fast.sh --all` зелёный; `sync-snippets.py --check` и
`check-skill-names.py` чистые. Длинные прогоны не запускались: по умолчанию оба скрипта гонят 2000 переводов.

## Решил сам
- Код `bonus.transfer.already-made-differently`: 409 получает только последний сегмент `already-*` (`id-already-used` давал 422).
- Сравнение повтора — метод агрегата, а не `if` по полям в хендлере.
- Проверка повтора раньше всех правил: заморозка или баланс после первого раза ответ не меняют.
- Одновременность в тесте: репозиторий-обёртка держит первого после чтения перевода 200 мс, пока не придёт второй;
  с блокировкой второй прийти не может.
- Клиент приёмки отправляет команды через `ICqrsDispatcher` (как `LoadRunner`), не по HTTP: у примера нет API.
  Суммы серии подобраны так, что отказ по балансу невозможен (до 6000 переводов), поэтому любой не-успех — расхождение.

## Ломающие изменения
`Koto.Testing`: a commit that adds an aggregate under a stored id throws a `DbException` (`SqlState` 23505) instead of
`InvalidOperationException`, so `TransactionBehavior` repeats the command, as on PostgreSQL.

```csharp
// before: the second creation threw out of the dispatcher
await act.Should().ThrowAsync<InvalidOperationException>();
// after: it is an answer, the handler's rule or general.aggregate.already-exists
(await dispatcher.SendAsync(command)).FirstError.Code.Should().Be("general.aggregate.already-exists");
```

## Метки сниппетов (`samples/Bonus`)
- `transfer` — агрегат с `AcceptRepeat`, событие, отказы (`Bonus.Domain/Transfers/Transfer.cs`);
- `transfer-command` — команда и хендлер с повтором (`Bonus.Application/Transfers/TransferPoints.cs`);
- `transfer-handlers` — `DebitTheSender` и `CreditTheRecipient` (там же; `AnnounceTheTransfer` в сниппет не входит).

## Текст рецепта для `domain-as-spec.md` (поток Е)
Префикс `bonus/` требует строки в `scripts/sync-snippets.py` (см. «Чужие файлы»).

---
### A transfer: two aggregates that change together

Points leave one account and arrive at another, in one commit. The operation is an aggregate of its own, `Transfer`;
a command changes only it, and the handlers of its domain event change the two accounts in the same transaction.

**The client chooses the id.** It generates a GUID once per intention ("send 30 points to Bob"), keeps it, and sends the
same id with the same data on every retry: after a timeout, a lost answer, a restart. A new intention gets a new id.

<!-- snippet:bonus/transfer -->
<!-- /snippet -->

<!-- snippet:bonus/transfer-command -->
<!-- /snippet -->

<!-- snippet:bonus/transfer-handlers -->
<!-- /snippet -->

**What a repeat answers.** The same id with the same sender, recipient and points: success, the same answer as the
first time, and nothing changes — even if an account has been frozen or emptied since. The same id with other data:
`bonus.transfer.already-made-differently` (409). A refused transfer is not stored, so sending it again judges it
afresh.

**Why `LockAsync`, and why first.** It locks both accounts in the order of their ids until the commit, so transfers
over the same accounts wait in turn instead of conflicting or deadlocking, and a second copy of the request waits and
then reads the stored transfer. What makes a transfer happen once is its id: it is the primary key. Two commands with
one id that share no account do not wait for each other; the second insert breaks the key, the command is repeated and
answers by the stored transfer: success for the same data, `bonus.transfer.already-made-differently` for other data.
---

В `sagas-and-outcomes.md`, «Ids from the client», вторую фразу заменить на ссылку:
`A transfer is such an operation: see "A transfer" in domain-as-spec.md.` В дереве решений «A rule over two
aggregates» — строка `| Moves something from A to B ("send points") | A transfer aggregate, see below |`.

## Текст для `src/Koto.Testing/README.md` (поток Е)
В строке таблицы `InMemoryUnitOfWork`, после «a commit over a change committed first throws `DBConcurrencyException`»:
> and a commit that adds an id already stored throws a `DbException` with `SqlState` 23505 — like PostgreSQL, so the
> command is repeated and answers by its own rule, or `general.aggregate.already-exists` after the last attempt.

## Чужие файлы
- `scripts/sync-snippets.py`, `SOURCES` (для сниппетов `bonus/…`):
  `"bonus": ROOT / "samples" / "Bonus",`

## Слияние с потоком А
- `TransferTests.cs` берёт двойники `Accounts`, `Transfers`, `Notices`, `Withdrawals`, `Clock` из `ScenarioTests.cs` и
  повторяет его регистрацию. Если А изменит их или добавит хендлерам зависимость, стартовая проверка назовёт, что
  дописать.
- `docs/domain-map.md` правят оба: при конфликте взять любую сторону и прогнать тесты примера дважды (первый прогон
  перепишет карту).

## Ревью
`round5/reviews/transfer.md`, вердикт «принять после исправлений».

| Замечание | Ответ |
|---|---|
| В1: тест охранял `LockAsync` случайно, рецепт называл не ту причину | Исправлено, все три пункта: `Meeting.Reads == 2`; абзац «Why LockAsync» заменён; тест «один id, разные счета, одновременно». Без `LockAsync` на исправленном двойнике красный («found 3») |
| В2: повторный `Add` в памяти — не то, что в базе | Исправлено по решению оркестратора: закрытый `DuplicateKey : DbException`, `23505`, текст прежний; 3 теста, до правки красные; XML-док |
| М1: состав `transfer-handlers` | Поправлена строка отчёта |
| М2: утверждения рецепта без тестов | `A_refused_transfer_is_not_kept_…`, `A_used_id_is_answered_before_the_new_data_is_judged` (мутация «`Points` раньше проверки повтора» — красный) |
| М3: скрипты | `kill` ждёт точку до 180 с; `count` вне 1…6000 — отказ до запуска (и в клиенте); клиент печатает `OVERLAPPED k of N` и падает, если пересеклась половина или меньше. Это пересечение запросов по времени; сколько вторых копий ждали именно блокировку, клиент не видит — это держит тест в памяти |
| М4: вставка рецепта в скилл | Передано потоку Е оркестратором |
| Не убита мутация `LockAsync([from])` | Оставлено: второй счёт нужен против взаимной блокировки встречных переводов, в памяти это не наблюдаемо |
| Наблюдения не о файлах потока (`Error` от EF на 23505, `__pycache__` в git, «fails on purpose») | Не трогал |

## Не сделано и почему
Длинные прогоны `kill -9` и одновременных запросов — по заданию их запускает оркестратор.

## Доп. задание: 23505 в журнале EF Core
`LostRaceLogging.IsLostRace` считает `23505` проигранной гонкой: `TransactionBehavior` такую попытку повторяет, а EF Core
писал её двумя строками `Error` со стеком. Тест `LostRaceLoggingTests.A_taken_key_is_logged_by_EF_Core_at_Debug_without_the_exception`
(пять попыток): до правки 10 строк `Error`, после — ни одной; ответ `general.aggregate.already-exists` и Warning 1104 —
прежние; строки 20102 и 10000 видны на `Debug` без исключения. `Koto.Infrastructure.EFCore.Tests`: 68 зелёных.

Следствие: нарушение уникального ключа вне команды (сид, фоновая запись) тоже уходит из строк EF Core в `Debug`;
исключение по-прежнему доходит до вызывающего.

README `Koto.Infrastructure.EFCore` (поток Е), абзац «A lost race is not an error in the log either» — заменить перечень:
> …lowers EF Core's own lines about a statement that lost a race for a row or for a key (`Database.Command[20102]`
> "Failed executing DbCommand", `Update[10000]`) to `Debug` without the exception: a row changed by another command, a
> serialization failure (`40001`), a deadlock (`40P01`), a lock timeout (`55P03`) and a unique violation (`23505`, a
> client's repeat of a creation). Outside a command the exception still reaches the caller. Every other database error
> keeps EF Core's `Error` with its stack trace.

Руководство миграции, «EF Core's lines about lost races» — в скобках «on a deadlock, serialization failure, lock timeout,
unique violation or optimistic conflict».
