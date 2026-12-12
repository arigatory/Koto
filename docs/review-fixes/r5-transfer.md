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

## Критерии приёмки
| Критерий | Доказательство |
|---|---|
| 1. Один рецепт: `Transfer`, обработчики, `LockAsync` | `TransferPoints.cs`; без строки `LockAsync` красный `Two_copies_of_a_transfer_at_once_…` |
| 2. Те же данные — успех, другие — отказ своим кодом | `A_transfer_sent_again_is_answered_as_the_first_time_and_nothing_moves`, `The_id_of_a_transfer_cannot_be_used_for_another_one` (from, to, points) |
| 3. Тесты красные без своего правила | До исправления 5 красных (`already-made`). Мутации: без проверки повтора — 5 красных; `AcceptRepeat` принимает всё — 3 красных; без `LockAsync` — 1 красный. Правила «мало баллов», «заморожен», «нет счёта» зелёные |
| 4. Скрипты на Postgres, ненулевой выход | Дымовые: `transfer-twice.sh 40` → 80 успехов, 40 переводов, 0 расхождений; `transfer-kill.sh 600 100` → `kill -9` после 105 из 600, все 600 повторены успешно, сумма 20000. Со старым поведением (отказ на повтор) `transfer-kill.sh` — 109 `MISMATCH`, выход 1 |
| 5. Метки и текст | ниже |

`dotnet build Koto.slnx` — 0 предупреждений; `scripts/test-fast.sh --all` зелёный; `sync-snippets.py --check` и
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
Для пакетов — нет (только пример).

## Метки сниппетов (`samples/Bonus`)
- `transfer` — агрегат с `AcceptRepeat`, событие, отказы (`Bonus.Domain/Transfers/Transfer.cs`);
- `transfer-command` — команда и хендлер с повтором (`Bonus.Application/Transfers/TransferPoints.cs`);
- `transfer-handlers` — `DebitTheSender`, `CreditTheRecipient`, `AnnounceTheTransfer` (там же).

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

**Why `LockAsync`, and why first.** It locks both accounts in the order of their ids until the commit, so transfers over
the same accounts wait in turn instead of conflicting or deadlocking. It also makes the repeat check reliable: a second
copy of the request that arrives while the first is running waits on the lock and then reads the stored transfer.
Without the lock both copies read "no such transfer".
---

В `sagas-and-outcomes.md`, «Ids from the client», вторую фразу заменить на ссылку:
`A transfer is such an operation: see "A transfer" in domain-as-spec.md.` В дереве решений «A rule over two
aggregates» — строка `| Moves something from A to B ("send points") | A transfer aggregate, see below |`.

## Чужие файлы
- `scripts/sync-snippets.py`, `SOURCES` (для сниппетов `bonus/…`):
  `"bonus": ROOT / "samples" / "Bonus",`
- `src/Koto.Testing/Fakes/InMemoryUnitOfWork.cs` (наблюдение, не правил): два одновременных `Add` одного id дают
  `InvalidOperationException` («added once»), а PostgreSQL — `23505`, который `TransactionBehavior` повторяет. В переводе
  это видно только в тесте без блокировки или при одном id с разными счетами одновременно; на Postgres этот случай
  (один id, разные счета) я не прогонял.

## Слияние с потоком А
- `TransferTests.cs` берёт двойники `Accounts`, `Transfers`, `Notices`, `Withdrawals`, `Clock` из `ScenarioTests.cs` и
  повторяет его регистрацию. Если А изменит их или добавит хендлерам зависимость, стартовая проверка назовёт, что
  дописать.
- `docs/domain-map.md` правят оба: при конфликте взять любую сторону и прогнать тесты примера дважды (первый прогон
  перепишет карту).

## Не сделано и почему
Длинные прогоны `kill -9` и одновременных запросов — по заданию их запускает оркестратор.
