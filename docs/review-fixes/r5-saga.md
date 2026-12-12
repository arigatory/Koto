# r5-saga: пример саги с партнёром (`samples/Bonus`)

Ветка `fix/rv5-saga`. Библиотека (`src/**`) не менялась. Первый коммит `26a3d9e` — код проб как есть (перенос
субагентом Sonnet), дальше — переработка.

## Сделано

`samples/Bonus` — программа лояльности: счета с баллами, перевод между счетами (поток Д) и две операции с внешним
партнёром по HTTP. Пять проектов в `Koto.slnx`: `Bonus.Domain`, `Bonus.Application`, `Bonus.Worker` (Postgres, Wolverine,
клиент партнёра, задачи), `Bonus.Partner` (поддельный партнёр), `Bonus.Tests`.

Три вида эффекта, правило одно: **у нас + у партнёра никогда не больше исходной суммы**.

| Вид эффекта | Пример | Состояния | Что делает срок (2 мин от запроса) | Что делает задача | Тесты |
|---|---|---|---|---|---|
| 1. Удержание: партнёр откладывает баллы клиента, клиент ничего не получил | `TopUp` — пополнение со счёта у партнёра | `AwaitingHold` → `Credited` \| `Refused` (+ флаг `ReleasePending`) | отказ сразу (`ExpireTopUpCommand`), снятие удержания ждёт подтверждения | `SettleTopUps`: `ReleasePending` → снять; срок → отказать; иначе → удержать тем же ключом | `TopUpTests.cs` |
| 2. Зачисление с отменой по ключу | `Withdrawal`, `Reward.Miles` | `AwaitingPartner` → `Cancelling` → `Refused` \| `Credited`; `AwaitingPartner` → `Credited` \| `Refused` | `StartCancellingCommand`: «отменяется», баллы не возвращаются; возврат только по `ConfirmCancelCommand`; отвергнутая отмена — `RejectCancelCommand` → `Credited` | `SettleWithdrawals`: `Cancelling` → отменить; срок → начать отмену; иначе → зачислить тем же ключом | `WithdrawalOfMilesTests.cs`, `WithdrawalTests.cs` |
| 3. Зачисление без отмены | `Withdrawal`, `Reward.GiftCard` | `AwaitingPartner` → `Credited` \| `Refused` (отказ — только код партнёра) | ничего не меняет: клиент читает `awaiting-partner`; человеку — строка `Error` | `SettleWithdrawals`: спрашивает исход тем же ключом, сколько потребуется | `WithdrawalOfAGiftCardTests.cs` |

Устройство (везде одно и то же):

- **Намерение** (`WithdrawPointsCommand`, `TopUpPointsCommand`) сохраняет агрегат в состоянии ожидания и отвечает сразу
  его нынешним видом (`WithdrawalDto`, `TopUpDto`). Id приходит от клиента и служит ключом всех вызовов партнёра. Повтор
  с теми же данными — успех с нынешним статусом, с другими — `bonus.withdrawal.already-requested-differently` /
  `bonus.top-up.already-requested-differently` (409). Так же, как перевод у потока Д.
- **Шаг** (`PartnerSteps`): вызов партнёра под ключом операции и команда, которая записывает ответ. `null` — ответ
  неизвестен, шаг будет сделан снова. Один и тот же код у консьюмера и у задачи.
- **`IsRefusal`** — по коду: отказ — только 4xx, все коды которого есть в списке, который контракт партнёра называет
  для этого вызова (`CreditRefusals`, `CancelRefusals`, `HoldRefusals`). Всё остальное (таймаут, обрыв, 5xx и 429 с
  любым телом — `PartnerClient` его не читает, открытый предохранитель, пустое или нечитаемое тело, код не из списка,
  голые 404/409) — неизвестно. Успех — только 2xx, в теле которого партнёр называет применённый ключ; иной 2xx
  (страница посредника, другой объект, другой ключ, 204) — тоже неизвестно (`bonus.partner.answer-not-understood`).
- **Сообщение** (`CreditAtThePartner`, `HoldAtThePartner`) — быстрый путь на политике повторов по умолчанию; у отмены
  и снятия удержания сообщений нет вовсе.
- **Задача** (`BatchJobBase<TItem>`, раз в 15 с) читает ожидающих из базы, делает тот же шаг и применяет срок. Раз за
  прогон пишет одну строку `Error` с числом операций, ждущих дольше срока в любом состоянии (дополнение 3 к дизайну).
  Кто ждёт, говорит домен: `Withdrawal.WaitsForThePartner` и `TopUp.WaitsForThePartner` — выражения, по которым
  фильтруют и запрос EF, и двойник в тестах.
- **Поддельный партнёр** (`Bonus.Partner/Programme.cs`): ключ применяется один раз, повтор получает сохранённый ответ;
  отказ — конверт Koto со своим кодом, хранится под ключом; отмена и снятие успешны и для невиданного ключа и запрещают
  его (дополнения 1 и 2); режимы: `FailBefore` (503 без действия), `LoseAnswer` (сделал и потерял ответ), `Down` (лежит:
  соединение рвётся), `MembersSpendAtOnce` (отверг отмену), неизвестный участник и нехватка баллов (отказ своим кодом).
  В тестах — в процессе теста через `WebApplicationFactory` и настоящий `PartnerClient`; для прогонов — отдельный процесс
  с теми же режимами через `POST /faults`.

По заметке оркестратора из ревью потока Д: пробные остатки убраны из моих файлов — `PrintTheTransfer` со сбоем «нарочно»
на каждом десятом событии заменён на `NoteTheTransfer` без сбоев и печати; удалены `LoadRunner`, режимы `dup` и `replay`,
старые скрипты `load/` (`w3`, `w4`, `check-w.sh`, `run.sh`, `fresh.sh`, `q.sh`, `partner-up.sh`), настройки запуска
`Bonus.Partner`. В файлах перевода (`**/Transfers/**`) пробных остатков не нашёл.

## Критерии приёмки

Все тесты — `dotnet test samples/Bonus/Bonus.Tests`: 138, из них 133 без Docker (идут в `scripts/test-fast.sh --all`,
2 с) и 5 с трейтом `Integration` на настоящем Postgres (`WaitingInPostgresTests`). Имена ниже — методы тестов.

Мутации, по факту. Мои первые 31 (агрегаты, задачи, шаги, `IsRefusal`, партнёр) краснели все, но набор был неполон:
из 25 мутаций ревьюера выжили 7 (M11–M15, M24, M25), две из них (M12, M13) снимали защиту инварианта при гонке. После
исправлений по ревью набор — 48 мутаций (мои 31, семь выживших у ревьюера, запросы EF, клиент партнёра), по одной на
прогон всего `Bonus.Tests` вместе с тестом на Postgres: краснят все 48.

| Критерий | Доказательство |
|---|---|
| Пример в `Koto.slnx`, сборка без предупреждений | `dotnet build Koto.slnx`: 0 предупреждений, 0 ошибок |
| Быстрые тесты без Docker, в общем прогоне | `scripts/test-fast.sh --all`: 17 проектов зелёные, `Bonus.Tests` — 111 |
| Вид 1: счастливый путь / потерянный ответ / партнёр лежит дольше срока / повтор шага после сбоя | `TopUpTests`: `The_message_gets_the_points_held_and_they_arrive`; `A_lost_answer_is_asked_again_under_the_same_key_and_the_points_are_held_once`; `A_partner_down_past_the_deadline_is_refused_at_once_and_the_release_is_repeated_until_confirmed` (с сообщениями и без); `A_step_cut_short_by_a_crash_is_made_again_and_the_key_is_applied_once` |
| Вид 1: удержание, пришедшее после отказа, снимается; снятие запрещает будущее удержание | `A_hold_that_answers_after_the_refusal_is_released_and_nothing_arrives`; `A_hold_the_partner_placed_and_lost_the_answer_is_released_after_the_deadline`; `FakePartnerTests.A_release_gives_the_held_points_back_and_forbids_the_key_also_one_not_seen_yet` |
| Вид 2: те же четыре | `WithdrawalOfMilesTests`: `The_message_credits_the_miles_at_the_partner`; `A_lost_answer_is_asked_again_…_the_miles_are_credited_once`; `A_partner_down_past_the_deadline_gets_a_cancellation_and_the_points_come_back_when_it_confirms` (с сообщениями и без); `A_step_cut_short_by_a_crash_…`, `A_cancellation_cut_short_by_a_crash_is_made_again_and_the_points_come_back_once` |
| Вид 2: баллы не возвращаются до подтверждённой отмены | `Miles_the_partner_credited_do_not_come_back_before_it_confirmed_the_cancellation` (W5 в малом: зачислил, потерял ответ, лёг) |
| Вид 2: отвергнутая отмена → «зачислено» | `A_cancellation_the_partner_rejects_ends_the_withdrawal_as_credited` |
| Вид 2: после подтверждённой отмены партнёр отвергает зачисление с тем же ключом | `After_a_confirmed_cancellation_the_partner_refuses_the_credit_that_was_still_on_its_way`; `FakePartnerTests.A_cancellation_of_a_key_the_partner_has_not_seen_succeeds_and_forbids_it` |
| Вид 2: поздний успех в «отменяется» ничего не меняет | `A_credit_that_answers_late_changes_nothing_while_the_withdrawal_is_cancelling` (сценарий и агрегат) |
| Вид 3: те же четыре | `WithdrawalOfAGiftCardTests`: `The_message_gets_the_gift_card_issued`; `A_lost_answer_is_asked_again_…_the_card_is_issued_once`; `A_partner_down_past_the_deadline_is_asked_until_it_answers_and_a_person_is_told` (с сообщениями и без); `A_step_cut_short_by_a_crash_…` |
| Вид 3: после срока не отказано, оповещение есть, после возврата партнёра — «зачислено» | `A_partner_down_past_the_deadline_is_asked_until_it_answers_and_a_person_is_told`; `A_card_the_partner_issued_and_lost_the_answer_is_never_refunded` |
| Сообщения не доходят вовсе: задача одна доводит каждый вид | `The_job_alone_tops_up_when_no_message_ever_arrives`, `The_job_alone_credits_the_miles_…`, `The_job_alone_gets_the_gift_card_issued_…` и варианты `messagesArrive: false` сценариев со сроком |
| Инвариант на каждом шаге каждого сценария | `BonusAndPartner.NothingIsDoubledAsync` вызывается после каждого ответа партнёра (обработчик HTTP `CheckAfterEveryCall`), после каждой доставки сообщений и каждого прогона задач; `EndsEvenAsync` в конце — равенство и никого в ожидании. Датчик поймал мои же первые тесты контракта партнёра (зачисление без списания у нас) |
| Оповещение о любом ожидании дольше срока, одна строка за прогон | `Whatever_waits_past_the_deadline_is_reported_to_a_person_in_one_line_a_run` («отменяется» тоже), `A_release_that_waits_past_the_deadline_is_reported_to_a_person` (ждущее снятие), `More_than_a_page_of_waiting_withdrawals_gets_one_line_a_run_and_every_one_its_step` (101 вывод, страница задачи — 100) |
| `IsRefusal`: тест на каждую строку таблицы ошибок `Koto.Infrastructure.Http` | `IsRefusalTests.Is_unknown_so_no_step_confirms_or_refuses` — 32 строки через настоящий `PartnerClient`, каждая проверяет все пять шагов; к 22 строкам таблицы добавлены: код из списка рядом с кодом не из списка, 500/502/503/504/429 с кодом из списка, 200 с другим объектом, 200 с чужим ключом, 200 со страницей посредника, 204. Исходные 22: 404, 409, 429, 503, обрыв соединения, открытый предохранитель, 408, 504, таймаут устойчивости, таймаут `HttpClient`, 400, 422, 500, 502, 401, 302, пустое тело 200, `null`, нечитаемый код в конверте, конверт не от эндпоинта, `general.aggregate.conflict`, код партнёра не из списка. Плюс: коды из списка — отказ; отказ одного вызова — не отказ другого; успех подтверждает |
| Повтор намерения (заметка оркестратора) | `ScenarioTests.A_withdrawal_is_requested_once_and_answered_by_its_id` (повтор — тот же вывод, списано один раз), `Another_withdrawal_under_the_same_id_is_refused`; `TopUpTests.A_top_up_sent_again_…`, `Another_top_up_under_the_same_id_is_refused` |
| Гонка «сообщение против задачи» (ревью, В1) | `TopUpTests.A_deadline_applied_from_a_stale_reading_does_not_refuse_a_top_up_that_was_credited_meanwhile`; `WithdrawalOfMilesTests.A_cancellation_started_from_a_stale_reading_does_not_return_the_points_of_a_refused_withdrawal_again`, `…does_not_cancel_a_withdrawal_that_was_credited_meanwhile`; `WithdrawalTests.A_cancellation_does_not_start_once_the_outcome_is_known` |
| Запрос задачи на настоящем Postgres (ревью, В2) | `WaitingInPostgresTests`: `The_job_finds_a_withdrawal_in_every_state_that_waits_and_in_no_other`, `The_job_finds_a_top_up_that_awaits_its_hold_or_its_release_and_no_other`, `Pages_cut_by_the_id_lose_nothing_and_repeat_nothing` (и для пополнений), `Only_what_waits_since_before_the_deadline_is_counted_for_a_person` |
| Скрипты приёмки W5 и W6 | `samples/Bonus/load/w5.sh`, `w6.sh` (ниже). Длинные прогоны не запускал (W6 оркестратора на `15e2d66`: 100 выводов, простой 240 с, `kill -9` — 90 снимков, максимум 40 000 из 40 000, конец равен, 150 мёртвых писем без replay). Дымовой прогон (`KILL=0 LOSING=8 SETTLE=60 TOP_UPS=110 load/w6.sh 120 10`, 30 с сценария, настоящие Postgres, Wolverine, Quartz): 230 операций, 9 снимков, максимум 40 000 из 40 000, конец 40 000, расхождений по ключам нет, код выхода 0; страничный запрос задачи ушёл в SQL как `"Id" > @lastId` |
| Метки сниппетов | список ниже; `sync-snippets.py --check` и `check-skill-names.py` чистые |

Чего дымовой прогон не покрывает: срок (2 минуты), `kill -9` и смерть сообщений в DLQ на настоящей инфраструктуре — это
длинные прогоны оркестратора.

## Как запускать `load/`

Нужен Docker (Postgres воркера — в контейнере самого скрипта, удаляется на выходе). Партнёр — отдельный процесс с
памятью, переживает `kill -9` воркера.

```bash
samples/Bonus/load/w5.sh [выводов=100] [простой, с=240]   # мили: отмена после срока
samples/Bonus/load/w6.sh [выводов=100] [простой, с=240]   # мили, сертификаты и пополнения сразу
```

Переменные: `TOP_UPS` (по умолчанию половина выводов), `KILL=0` (без `kill -9`), `LOSING` (секунд потерянных ответов до
простоя, 20), `SETTLE` (сколько ждать конца после возврата партнёра, 300). Ход: партнёр делает и теряет каждый ответ →
лежит `простой` секунд → через восьмую часть простоя воркер убит `-9` и поднят → партнёр здоров → ждём, пока никто не
ждёт. Снимки раз в 3 с в `snapshots.log`: `ours`, `theirs`, `sum`. Снимок берётся между двумя чтениями партнёра с
одинаковым счётчиком запросов, то есть три числа относятся к одному моменту (иначе чтение «у нас» и «у партнёра» в
разные моменты давало бы ложное превышение). Код выхода ненулевой, если: снимок выше исходной суммы; конец не равен
исходной; ключ расходится (у нас `Credited` — у партнёра не `credited`/`held`, у нас `Refused` — у партнёра
`credited`/`held`, ключ партнёра нам неизвестен); кто-то остался ждать (то есть без replay DLQ не сошлось); осталось
хотя бы одно мёртвое письмо. `DEAD_LETTERS=any` снимает последнее требование — для прогона на политике повторов по
умолчанию (строка правила в `Program.cs` снята): там сообщения шагов умирают за время простоя. Replay не делается
никогда.

## Метки сниппетов (для потока Е)

Префикс `bonus/` (строка в `scripts/sync-snippets.py` — см. «Чужие файлы»; тот же префикс у потока Д).

| Метка | Строк | Что показывает | Файл |
|---|---|---|---|
| `saga-states` | 11 | состояния вывода | `Bonus.Domain/Withdrawals/Withdrawal.cs` |
| `saga-aggregate` | 108 | агрегат целиком (для рецепта велик — берите части) | там же |
| `saga-deadline-cancel` | 22 | вид 2: `StartCancelling` / `ConfirmCancel` / `RejectCancel` | там же |
| `saga-deadline-hold` | 36 | вид 1: `ConfirmHold` / `Expire` / `ConfirmRelease` | `Bonus.Domain/TopUps/TopUp.cs` |
| `saga-intent` | 29 | команда намерения: блокировка, повтор, ответ статусом | `Bonus.Application/Withdrawals/WithdrawPoints.cs` |
| `saga-intent-handlers` | 28 | списание и сообщение — обработчики доменного события | там же |
| `saga-outcomes` | 90 | все команды исхода вывода | `Bonus.Application/Withdrawals/SettleWithdrawal.cs` |
| `saga-outcome-cancel` | 16 | одна команда исхода: подтверждённая отмена, возврат | там же |
| `saga-is-refusal` | 7 | `IsRefusal` | `Bonus.Worker/Partner/PartnerSteps.cs` |
| `saga-step` | 19 | шаг: вызов + команда исхода (зачисление и отмена) | там же |
| `saga-partner-client` | 30 | клиент партнёра: ключ, успех только с ключом, 5xx и 429 по статусу | `Bonus.Worker/Partner/PartnerClient.cs` |
| `saga-consumer` | 9 | шаг консьюмера | `Bonus.Worker/Subscribers/CreditAtThePartner.cs` |
| `saga-job` | 51 | задача по состоянию: выборка, оповещение, шаг | `Bonus.Worker/Jobs/SettleWithdrawals.cs` |
| `saga-kinds-of-credit` | 11 | отличие видов 2 и 3: три ветки задачи | там же |
| `saga-kind-hold` | 9 | вид 1: три ветки задачи | `Bonus.Worker/Jobs/SettleTopUps.cs` |
| `saga-wiring` | 5 | подключение задач | `Bonus.Worker/Program.cs` |
| `saga-discard` | 4 | правило сервиса: сообщение шага, на который партнёр не ответил, не повторяется и не хранится | там же |

Имена совпадают с черновиком рецепта (`ConfirmCreditCommand`, `StartCancellingCommand`, `RefuseWithdrawalCommand`,
`ConfirmCancelCommand`, `RejectCancelCommand`, `PartnerSteps.CreditStepAsync` / `CancelStepAsync`, `SettleWithdrawals`,
`WaitingWithdrawal`, `FindWaitingWithdrawalsQuery`).

## Решил сам

- Два агрегата: `Withdrawal` (баллы уходят к партнёру — виды 2 и 3 по `Reward`) и `TopUp` (баллы приходят — вид 1).
  Удержание по природе «партнёр берёт у клиента», зачисление — «партнёр даёт клиенту»; один агрегат на оба направления
  читался бы хуже.
- Отказ — явный список кодов партнёра на каждый вызов, а не «любой конверт с кодом» и не класс статуса: код не из
  списка может означать что угодно, а ошибка здесь — задвоение.
- У отмены и снятия удержания нет сообщений: их ведёт только задача (15 с). Одна дорога, и нечему умирать в DLQ.
- Порог оповещения — тот же срок; оповещение — запрос-счётчик на первой странице задачи, а не строка на агрегат.
- Отказ партнёра `partner.credit.cancelled`, пришедший в «отменяется», возвращает баллы так же, как подтверждённая
  отмена: партнёр этим кодом говорит, что под ключом ничего нет и не будет.
- Поддельный партнёр хранит состояние в памяти; «лежит» в процессе — обрыв соединения до любой работы, а не убийство
  процесса (иначе память теряется). `kill -9` — только воркеру.
- W5 и W6: в примере одна политика повторов (по умолчанию), поэтому сценарий один (`saga-outage.sh`), а отличаются
  прогоны составом: W5 — мили (случай пробы «+289 баллов 8,5 минуты»), W6 — все три вида сразу.
- Снимок суммы берётся между двумя чтениями партнёра с равным счётчиком запросов (см. выше).
- Контрактные тесты партнёра идут без сервиса: проверка суммы справедливо красит зачисление без списания.
- Тесты агрегата вывода вынес в `WithdrawalTests.cs`; в `TransferAndWithdrawalTests.cs` остались только два теста
  перевода, которые поток Д переносит к себе.
- Запрос задачи проверяет `WaitingInPostgresTests` (трейт `Integration`, общий контейнер `tests/Shared`): по ревью (В2)
  в памяти не проверялся весь запрос, а не только его перевод в SQL.
- Фильтр ожидающих живёт в домене выражением (`Expression<Func<Withdrawal, bool>>`): домен остаётся чистым
  (`System.Linq.Expressions` — BCL), а «кто ждёт партнёра» — знание агрегата, рядом с его состояниями.
- Успех партнёра — тело с применённым ключом, одинаково у всех четырёх вызовов; `creditId`/`holdId` саге не нужны и
  убраны. Один разбор ответа в `PartnerClient.ApplyAsync` вместо четырёх.
- Ответы ≥500 и 429: `PartnerClient` снимает тело до `ReadResultAsync`, дальше их классифицирует библиотека по статусу.
- Клиент приёмки (`SagaAcceptance`, режим `run`) шлёт намерения изнутри воркера: `kill -9` тогда бьёт и по клиенту, и по
  обработке, как в пробе.
- `samples/Bonus/README.md` — короткая страница примера (таблица видов, устройство, тесты, прогоны).

## Находки для библиотеки

1. **Консьюмер не может сказать «записывать нечего, доведёт задача».** `ToCommandAsync` обязан вернуть команду, поэтому
   неизвестный ответ партнёра — исключение (`PartnerDidNotAnswerException`). Цена: строка `Error` со стеком на каждую
   попытку каждого сообщения (в дымовом прогоне — ~16 строк в секунду при 230 операциях) и мёртвое письмо на каждое
   сообщение за время простоя, хотя ничего не сломано и человеку делать нечего. Рекомендую: `ToCommandAsync` может
   вернуть «команды нет» (например, `null`): сообщение считается обработанным без отметки и без повторов. Тогда рецепт
   — «консьюмер делает шаг один раз, остальное задача», а DLQ и `Error` снова значат «нужен человек».
   По решению оркестратора № 20 пример берёт уже принятую дорогу — правило сервиса по типу исключения
   (`OnException<PartnerDidNotAnswerException>().Discard()`): мёртвых писем от простоя нет, повторов нет, остаётся
   одна строка `Error` 2014 на сообщение. С ответом «команды нет» не было бы и её; предложение владельцу в силе.
2. **`RemoteError` не несёт HTTP-статус** (ревью, В3): рецепт не может отличить отказ партнёра (4xx с кодом) от сбоя с
   тем же кодом в теле 5xx. В примере обход — клиент не читает тело у ≥500 и 429. Рекомендую: статус в `RemoteError`
   либо `ReadResultAsync`, который на ≥500 и 429 конверт не читает. Уходит владельцу предложением.
3. **Нечитаемый 2xx — исключение** (ревью, М1): `ReadResultAsync<T>` на `200 <html>` бросает `JsonException`, хотя
   таблица ошибок обещает, что сбой ответа — это результат, а не исключение. В примере — `catch (JsonException)` в
   `PartnerClient`. Рекомендую код вроде `general.response.malformed` (502).
4. Мелочь: `ConfirmCreditCommand` и ему подобные приходят и от консьюмера, и от задачи одновременно; сейчас это
   безопасно состоянием агрегата и токеном версии. Отдельного средства не нужно, но в рецепте стоит сказать, что
   команда исхода обязана быть идемпотентной по состоянию.

## Ломающие изменения

None. The library is not changed; `samples/Bonus` is new in this release.

## Тексты для README, скилла, руководства миграции

For `samples/README.md` (stream Е owns the file):

> **`samples/Bonus`** — a saga with an outside partner over HTTP, and a transfer between two aggregates. Three kinds of
> the partner's effect, one rule — ours + theirs is never above what there was: a hold (`TopUp`: the deadline refuses at
> once, the release is repeated), a credit the partner can cancel (`Withdrawal` of miles: the deadline starts a
> cancellation, the points come back only after the partner confirmed it), a credit it cannot cancel (`Withdrawal` of a
> gift card: the deadline refuses nothing, the job asks under the same key and a person is told). A message is the fast
> path; a job over the state in the database is the guarantee. Tests run without Docker against a fake partner;
> `load/w5.sh` and `load/w6.sh` are the acceptance under failures.

For the saga recipe (facts in the sample's final names):

> - **States.** `AwaitingPartner`, `Cancelling`, `Credited`, `Refused`; the client reads `awaiting-partner`,
>   `cancelling`, `credited`, `refused` (with a reason) by the id of the intent. A credit that cannot be cancelled still
>   reads `awaiting-partner` after the deadline.
> - **The intent answers a repeat.** The id comes from the client. The same request again: success with the operation as
>   it is now. Other data under the same id: `*.already-requested-differently` (409). Lock the account first, then look
>   the operation up.
> - **One step, two callers.** A step is a call to the partner under the operation's key plus the command that records
>   the answer; it returns `null` when the answer is unknown. The consumer makes it once the intent is committed
>   (`?? throw new PartnerDidNotAnswerException(…)`); the job makes it for everything that waits in the database, and
>   only the job applies the deadline. A cancellation and a release have no message at all.
> - **`IsRefusal`.** A refusal is a 4xx whose every code the partner's contract lists for that call. A timeout, a broken
>   connection, 5xx and 429 whatever their body (the client does not read it: `saga-partner-client`), an open circuit,
>   an empty or unreadable body, a bare 404 or 409, a code the list does not have — unknown: the call may have been
>   applied, so the step neither confirms nor refuses.
> - **A success is the partner's too.** A 2xx confirms a step only when its body names the key the partner applied. A
>   page of a proxy, another object, another key, 204 — unknown.
> - **A command of the job may arrive after the consumer's outcome.** The job decides by what it read; meanwhile the
>   message may have recorded a credit, a hold or a refusal. Every command of the job checks the state and does not
>   trust the snapshot: `StartCancelling` and `Expire` change nothing unless the operation still awaits the partner.
> - **The deadline, by the kind of effect.** A hold: refuse at once, repeat the release until confirmed. A credit with a
>   cancel: `Cancelling`; return ours only on a confirmed cancellation; a rejected cancellation ends as `Credited`; a
>   credit that answers late while `Cancelling` changes nothing. A credit without a cancel: refuse nothing, keep asking
>   under the same key, alert a person.
> - **What the partner must do for you.** Apply a key once and repeat its answer, refusals included. A cancellation (a
>   release) of a key it has not seen succeeds and forbids the key — otherwise a request still on its way lands after
>   it. A partner that can do neither is the third kind. It keeps a key and its ban for at least as long as an operation
>   may wait on your side: a partner that forgets keys after a day credits a repeat again and lets a cancelled key
>   through. The alert about operations past the deadline is the signal that this time is running out.
> - **A repeat of the intent answers with the operation as it is now**, not with the first answer: the first answer says
>   `awaiting-partner`, a repeat may say `credited`. Other data under the same id is refused.
> - **A partner that hangs slows the job.** The job goes through the waiting ones one call at a time. If the partner
>   does not drop the connection but hangs until the timeout, and the circuit is not open yet, a run over a hundred
>   operations takes minutes and the deadline is applied that much later. The invariant does not suffer; give the
>   partner's client a short timeout.
> - **Nothing waits in silence.** Once a run the job writes one `Error` line with the number of operations that have
>   waited past the deadline, in any waiting state.
> - **Every outcome command is idempotent by the aggregate's state**: the consumer and the job may send the same one.
> - **An outage of the partner leaves no dead letters.** The message is the fast path, the job makes the step, so a
>   message whose step the partner did not answer is neither retried nor kept — a service-wide rule for the consumer's
>   exception (`saga-discard`): `opts.Policies.OnException<PartnerDidNotAnswerException>().Discard();`. One `Error`
>   line (2014) a message instead of one an attempt; the dead letter queue stays a sign of a real failure, because every
>   other exception keeps Koto's retries. Only consumers of a step that a job makes too may throw this exception.
>   Without the rule the saga is as correct: the step messages die during the outage and need no replay.

Migration guide: nothing.

## Чужие файлы

- `scripts/sync-snippets.py`, словарь `SOURCES` (та же строка, что просит поток Д):
  `"bonus": ROOT / "samples" / "Bonus",` и в описании модуля: `` `bonus/…` from samples/Bonus ``.
- `samples/README.md` — абзац про `samples/Bonus` (текст выше).
- `CLAUDE.md`, «Текущий статус»: `samples/Bonus` — эталон саги с партнёром и перевода; приёмка под сбоями —
  `samples/Bonus/load/`.

Слияние с потоком Д (`fix/rv5-transfer`):

- `Bonus.Tests/TransferTests.cs` (файл Д) повторяет регистрацию `ScenarioTests.cs`; у хендлеров появилась зависимость
  `ITopUpRepository`. После слияния в его регистрацию добавить `.AddScoped<ITopUpRepository, TopUps>()` (двойник
  `TopUps` лежит в `ScenarioTests.cs`), иначе стартовая проверка назовёт недостающую зависимость.
- Пробное слияние (`git merge-tree`) с `04dbc00` даёт два конфликта, оба решаются без чтения кода:
  `Bonus.Tests/TransferAndWithdrawalTests.cs` — удалить файл целиком (`git rm`): у меня в нём остались только два теста
  перевода, у Д — только старые тесты вывода; тесты перевода живут в `TransferTests.cs`, вывода — в `WithdrawalTests.cs`;
  `docs/domain-map.md` — взять любую сторону и прогнать тесты примера дважды (первый прогон перепишет карту).
  `ScenarioTests.cs` и `Program.cs` сливаются сами.
- `Bonus.Worker/Subscribers/PrintTheTransfer.cs` у меня переименован в `NoteTheTransfer.cs` без сбоя «нарочно»;
  `Bonus.Worker/Load/LoadRunner.cs` удалён (Д его не менял, у него свой `TransferAcceptance`); режим `run` теперь шлёт
  намерения саги (`SagaAcceptance`). `Load/Accounts.cs` и режим `setup` с его строками `SETUP-DONE` / `OPEN` оставлены —
  ими пользуются скрипты Д.
- `Bonus.Worker/Program.cs`: Д добавил строку режима `transfer` после `var host = builder.Build();`, я менял блок перед
  ней — обе правки нужны.
- `load/transfer-common.sh` (Д) и `load/saga-outage.sh` одинаково поднимают Postgres; общую часть можно вынести после
  слияния.

## Не сделано и почему

- Длинные прогоны W5/W6 и `kill -9` — по заданию их запускает оркестратор.
- Метка «обязательное сообщение» и любые правки библиотеки — вне задания; что нашлось, записано в «Находки».
- HTTP-эндпоинтов у примера нет (воркер без API): `GET` по id намерения показан запросами `GetWithdrawalQuery` /
  `GetTopUpQuery`, статус — строкой в DTO.

## Слияние с интеграционной веткой

`fix/review-2026-12` (`00f1003`, потоки В и Д) влита в ветку. Конфликты решены, как описано выше:
`TransferAndWithdrawalTests.cs` удалён, `docs/domain-map.md` перегенерирован, в `TransferTests.cs` добавлена
регистрация `ITopUpRepository`. Строки про `bonus` в `scripts/sync-snippets.py` в интеграции ещё нет, своей копии у меня
не было — её добавит поток Е. Ответ оркестратора на вопрос про «команды нет»: библиотеку не меняем, консьюмер бросает
исключение; предложение уходит владельцу. В README примера и в тексты для Е добавлена строка: мёртвые письма шагов саги
после простоя повторять не нужно.

Проверки на слитой голове: сборка `Koto.slnx` без предупреждений; `Bonus.Tests` — 118 зелёных (111 моих и 7 тестов
перевода потока Д); `sync-snippets.py --check` и `check-skill-names.py` чистые; дымовые прогоны `load/w6.sh` (230
операций, сумма сошлась) и `load/transfer-twice.sh 200` прошли — новые стартовые проверки потока В и ответ двойника на
повторный `Add` (поток Д) примеру не мешают. `scripts/test-fast.sh --all`: первый прогон красный из-за одного теста вне
моей зоны, повторный зелёный (см. ниже).

Нестабильный тест не из моих файлов: `Koto.Api.FastEndpoints.Tests.StrictBindingEndpointTests
.A_command_with_nothing_in_the_body_takes_the_json_header_and_no_body` один раз упал с `JsonSerializerOptions instance
is read-only` в `KotoJson.UseStrictBinding` (`KotoFastEndpointsConfig.cs:106`) — похоже на гонку: общие настройки JSON
FastEndpoints правит второй тестовый хост, когда первый ими уже пользовался. Восемь повторов проекта подряд зелёные.
Слияние этот пакет не трогает.

## Ревью

Ревью: `docs/koto-review-2026-12/round5/reviews/saga.md` (Opus 5.5, голова `15e2d66`): «принять после исправлений»,
блокеров 0, важных 3, мелочей 5. Перед исправлениями влита `fix/review-2026-12` (`773a1da`, потоки В, Д, Ж) — без
конфликтов.

| Замечание | Что сделано |
|---|---|
| **В1.** Гонка «сообщение против задачи» не покрыта: `TopUp.Expire` и `Withdrawal.StartCancelling` без проверки состояния оставляли тесты зелёными (M12, M13) | Принято. Тесты R1–R3 ревьюера вошли в набор под именами правил (`TopUpTests`, `WithdrawalOfMilesTests`: команда задачи приходит после исхода консьюмера) и тест агрегата `A_cancellation_does_not_start_once_the_outcome_is_known`. M12 красит 1 тест, M13 — 3. В README примера и в тексты для потока Е добавлена строка «команда задачи может прийти после исхода консьюмера: каждая команда задачи проверяет состояние, а не верит снимку» |
| **В2.** Запрос задачи в production не проверялся: двойник со своей копией фильтра (M24, M25) | Принято; моё «в памяти не проверяется только перевод в SQL» было неверно. Фильтр один: `Withdrawal.WaitsForThePartner` и `TopUp.WaitsForThePartner` — выражения в домене (BCL, домен чист), их берут и EF-репозитории, и двойники. `WaitingInPostgresTests` (трейт `Integration`, `tests/Shared/DockerTests.props` + `TestPostgres`): агрегаты во всех состояниях, `WaitingAsync` возвращает ровно ожидающих, страницы по id (по 3) ничего не теряют и не повторяют, `CountWaitingSinceAsync` считает по сроку. M24/M25 в домене красят 10 и 8 тестов (и быстрые, и на Postgres); собственный фильтр в EF-запросе, страница без отсечения по id, неверный порядок, счётчик без срока — красят тесты на Postgres. Строка README про Docker уточнена |
| **В3.** 5xx и 429 с кодом из списка считались отказом | Принято. `PartnerClient.SendAsync` снимает тело у ответов ≥500 и 429 до `ReadResultAsync`, дальше их читает библиотека по статусу: «неизвестно». Строки таблицы: 500, 502, 503, 504, 429 с кодом из списка. Комментарий `IsRefusal` говорит «4xx»; клиент — сниппет `saga-partner-client`. Библиотека не тронута; предложение про статус в `RemoteError` — в «Находках» |
| **М1.** 2xx, который нельзя приписать партнёру, подтверждал шаг; нечитаемый 2xx — исключение | Принято. Успех — только тело с ключом, который применил партнёр (один разбор на все четыре вызова, `creditId`/`holdId` убраны: саге они не нужны); поддельный партнёр отвечает так же. Нечитаемый 2xx — `bonus.partner.answer-not-understood`, а не `JsonException`. Строки: 200 с другим объектом, с чужим ключом, со страницей посредника, 204 — для каждого из пяти шагов |
| **М2.** Срок хранения ключа у партнёра | Принято, строкой в тексты для потока Е («What the partner must do for you») |
| **М3.** Повтор намерения отвечает нынешним состоянием | Принято, строкой в тексты для потока Е |
| **М4.** `TopUp.Refuse` и `RejectCancel` без проверки состояния (M11, M14) | Принято: `TopUpTests.A_refusal_that_arrives_after_the_points_did_changes_nothing`, `WithdrawalTests.A_rejection_that_arrives_after_the_cancellation_was_confirmed_changes_nothing`; обе мутации красят |
| **М5.** `IsRefusal`: `Any` вместо `All` (M15) | Принято: строка «код из списка рядом с кодом не из списка»; M15 красит |
| Подозрение: подвисающий партнёр замедляет задачу | Строкой в тексты для потока Е |
| «31 мутация, каждая краснит» | Поправлено по факту в «Критериях приёмки» |

Попутно: вывод ошибок снимка в `load/saga-outage.sh` уходит в `snapshot-errors.log` (при остановке наблюдателя в консоль
попадал `BrokenPipeError`).

Проверки после исправлений: `dotnet build Koto.slnx` — 0 предупреждений; `Bonus.Tests` — 138 зелёных (133 быстрых и 5 на
Postgres); `scripts/test-fast.sh --all` — 17 проектов зелёные; `sync-snippets.py --check` и `check-skill-names.py`
чистые; дымовой `KILL=0 LOSING=8 SETTLE=60 TOP_UPS=110 load/w6.sh 120 10` — `OK`, 230 операций, максимум 40 000 из
40 000, конец 40 000.

## Шум после простоя (решение оркестратора № 20)

Находка новичков: после простоя партнёра все сообщения шагов саги лежат в мёртвых письмах, журнал забит строками `Error`
повторов. Влита `fix/review-2026-12` (`e8e8c2a`, поток Б; моя ветка уже была в ней — слияние перемоткой).

- **Правило** — `Bonus.Worker/Program.cs`, сниппет `saga-discard`:
  `opts.Policies.OnException<PartnerDidNotAnswerException>().Discard();` с комментарием-правилом. Дорога из README
  `Koto.Messaging.Wolverine`: правило сервиса по типу исключения выигрывает у общей политики Koto. Публичный API не
  менялся, флагов в приложении нет.
- **Кто бросает исключение** (проверено по коду): только `CreditAtThePartner` и `HoldAtThePartner`, в `?? throw` после
  шага, вернувшего `null`. Оба шага покрыты задачами: вывод в `AwaitingPartner` и пополнение в `AwaitingHold` входят в
  общий фильтр ожидающих (`WaitingInPostgresTests`). Отмена и снятие удержания сообщений не имеют вовсе.
- **Транспортные сбои приходят в шаг результатом, а не исключением**: `PartnerClient.SendAsync` выполняется внутри
  задачи, которую ждёт `ReadResultAsync`, и библиотека превращает `HttpRequestException`, `TimeoutRejectedException`,
  `BrokenCircuitException` и таймаут `HttpClient` в `general.remote.*`; нечитаемый 2xx клиент ловит сам. Каждый случай —
  строка `IsRefusalTests.Is_unknown_so_no_step_confirms_or_refuses` (обработчик HTTP бросает само исключение), шаг
  возвращает `null`. Приводить что-либо к исключению в `PartnerSteps` не пришлось. Любое другое исключение консьюмера
  (настоящий сбой) по-прежнему идёт в повторы Koto и в мёртвые письма.
- **Датчик**: `load/saga-check.py` требует 0 мёртвых писем; `DEAD_LETTERS=any` снимает требование — для прогона на
  политике по умолчанию (строка правила снята). Проверено: без правила тот же прогон падает с
  `FAIL: 60 dead letters: the outage of the partner must leave none`.
- **Тест на настоящем хосте Wolverine в `Bonus.Tests` не добавлял**: правило — строка `Program.cs` (top-level), хост в
  тесте повторил бы эту строку, а не проверил её; сам приоритет правила сервиса над политикой Koto уже закреплён в
  библиотеке (`OwnRetryPolicyTests`). Строку в `Program.cs` держит датчик `load/` (W5, W6, дымовой прогон).
- **Модель доставки в тестах не ослаблена**: сообщение, консьюмер которого не получил ответа, в тестах остаётся и может
  прийти позже — это более тяжёлый случай (позднее сообщение после падения воркера), комментарий в `BonusAndPartner`
  это говорит.
- **README примера**: абзац «No dead letters after an outage» переписан под правило; пункт «The message» и шапки
  `load/saga-outage.sh`, `load/w6.sh` — тоже. Тексты для потока Е обновлены (пункт «An outage of the partner leaves no
  dead letters», сниппет `saga-discard`).

Дымовой прогон `KILL=0 LOSING=8 SETTLE=60 TOP_UPS=20 load/w6.sh 40 150` (60 операций, простой 150 с — дольше лестницы
повторов), оба раза сумма на 59 снимках не выше 40 000, конец 40 000, `Credited=20, Refused=40`, никто не ждёт:

| | Мёртвых писем | Строк `Error` в журнале воркера | из них 2014 | Строк в журнале |
|---|---|---|---|---|
| без правила (политика по умолчанию) | 60 | 506 | 420 (7 попыток × 60) | 6113 |
| с правилом | 0 | 81 | 60 (1 × 60) | 1463 |

Остальные строки `Error` с правилом: 11 — открытие предохранителя, 3 — повтор клиента HTTP, 7 — оповещения задач о
ждущих дольше срока. Без правила к ним добавлялись 60 строк Wolverine о перемещении в мёртвые письма.

Мелочь для библиотеки: текст 2014 говорит «the event will be retried or moved to the dead letter queue» и под правилом
`Discard` — сообщение не будет ни повторено, ни сохранено. С ответом «команды нет» (находка 1) строки не было бы вовсе.

Проверки: `dotnet build Koto.slnx` — 0 предупреждений; `Bonus.Tests` — 138 зелёных; `scripts/test-fast.sh --all` — 17
проектов зелёные; `sync-snippets.py --check` и `check-skill-names.py` чистые. Длинный W6 с `kill -9` на правиле не
запускал — он за оркестратором (после `kill -9` поднятый воркер заново получает свои сообщения, и они отбрасываются тем
же правилом).
