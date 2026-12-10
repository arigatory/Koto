# Раунд 3, поток map-testing: карта домена по ADR-040, Koto.Testing, Koto.Scheduling

Ветка `fix/rv3-map-testing` от `fix/review-2026-12` (`d049ba7`). Бриф:
`/Users/ivan/source/koto/docs/koto-review-2026-12/fix3-briefs/map-testing.md`. Ничего не запушено, версия не менялась
(0.5.0-preview.10). ADR-044 не понадобился: карта реализует раздел 3.7 ADR-040, отдельного решения нет.

## Что сделано

| Находка | Итог | Где проверено |
|---|---|---|
| ADR-040 §3.7: карта показывает цепочку | **Сделано.** У команды после строки «Calls … Raises …» блок «In the same transaction»: событие → обработчик (`IDomainEventHandler<T>`, найден по имени `Koto.Application.IDomainEventHandler``1`), какие агрегаты он меняет и через какие операции, какие события поднимает (каскад вложенным списком; событие, которое уже есть в цепочке, помечено «a loop: the commit stops it», и обход на нём останавливается), какие интеграционные события публикует. Отказы обработчиков (собранные на месте и отказы вызванных операций) попадают в таблицу ответов команды. У доменного события в разделе «Domain events» строка «handled by …». Обработчиков доменных событий на очереди карта не знает и не показывает (`DomainEventHandler<T>` из Wolverine она и раньше не разбирала) | `tests/Koto.Testing.Tests/DomainMapReactionsTests.cs`, фикстура `tests/Fixtures/Points` (перевод баллов: зачисление получателю с отказом, объявление интеграционным событием, каскад в книгу учёта, намеренный цикл) |
| review3-core Н-9: статическая фабрика ошибок в «Domain services and facts» | **Исправлено.** Метод, который возвращает ошибку (`BasketErrors.Closed()`), — не правило: в операции не входит; тип из одних таких методов не попадает в раздел. Отказ `Basket.Close` по-прежнему виден (вызов фабрики прослеживается) | тот же тест (`AccountErrors`); `shop3probe` из ревью: `BasketErrors` в карте нет, `Close()` refuses `BasketIsClosed` |
| review3-core Н-9: строка `binding` перечисляет поля маршрута | Без изменений: так задумано, вступление карты это оговаривает (ревьюер подтвердил) | — |
| probe3-a Н3: «Domain services and facts» показывает не то | **Исправлено.** Данные факта/сервиса — параметры публичного конструктора, а не все свойства (`Money` без публичного конструктора — просто `Money`); у типа перечислены условия — вычисляемые публичные `bool`-свойства с их `<summary>` (`HasUnpaidFines` → `bool`); факт без методов попадает в раздел, если он параметр операции агрегата (`ReaderStanding`); новый раздел «Entities»: сущности внутри агрегатов с владельцем, условиями и операциями (`Loan` (inside `Book`) с `DaysOverdue`) | `DomainMapReactionsTests` (`TransferLimit`, `Bonus`, `Receipt`); карта домена пробы `probe3-a` (Library), собранная из исходников против этой ветки: `Money` → `Money` + `IsZero`, `ReaderStanding(ReaderId Reader, int BooksOnLoan, Money UnpaidFines)` + `HasUnpaidFines`, `Loan (inside Book)` + `DaysOverdue` |
| probe3-a Н2: `InMemoryRepository.All` копирует всё хранилище | **Исправлено.** `All` заменён на `Where(predicate)`: условие читает зафиксированную копию, в единицу работы копируются только найденные агрегаты; свои незафиксированные изменения единица работы видит как раньше, найденный агрегат — тот же экземпляр, что вернёт `GetByIdAsync`. Изоляция не потеряна: условие не получает изменяемых объектов чужих единиц работы, копия по-прежнему одна на единицу работы | `InMemoryPersistenceTests.A_query_copies_only_what_it_finds_and_works_on_the_copies`: 1 001 карта в хранилище, запрос по одной — меньше 200 КБ выделений; со старой семантикой (копировать всё, потом фильтровать) тот же тест даёт 1 470 840 Б |
| probe3-a Н5: часы с `Advance` | **Исправлено в эталоне и README.** В `Shop.Tests` одни часы (`Clock` с `Advance`, сниппет `koto/test-clock`), дубль без `Advance` из `CancelOrderTests` удалён; README Koto.Testing показывает сниппет рядом со сценарием | `Shop.Tests` 36/36, `sync-snippets --check` |
| probe3-a Н5: `using AwesomeAssertions;` без `using Koto.Testing.Assertions;` → `does not contain a definition for 'BeSuccess'` | **Исправлено.** Пакет кладёт `build/Koto.Testing.props` с `<Using Include="Koto.Testing.Assertions" />`: при включённых implicit usings (скилл их требует) пространство подключено само | пакет `0.0.0-maptest1` в изолированном `globalPackagesFolder`, потребитель с одним `using AwesomeAssertions;` и `Result.Ok.Should().BeSuccess()` собирается и работает |
| probe3-a Н5: пример `Entity<TId>`, VO в `details`, хендлер без `await` | В скилле (см. ниже); код не нужен. Сущности теперь видны в карте | — |
| review3-core Н-8: своё хранилище `Shop.Api` | **Исправлено одной строкой**, как предложил ревьюер: комментарий в `Program.cs` говорит, что хранилище только для запуска примера (команда работает с самим хранимым агрегатом), и называет `AddKotoInMemoryPersistence()` для прототипа | — |
| review3-core Н-7, часть 1 | **Сделано по решению владельца** (после первого отчёта): `PlaceOrderValidator` удалён; новый запрос `FindOrdersQuery(OrderStatus? Status, int Page, int PageSize) → PagedList<OrderDto>` (`PagedList` из `Koto.Application`), хендлер на `IOrderRepository.FindAsync(bool? cancelled, page, pageSize)`, `FindOrdersValidator` (`Page >= 1`, `PageSize` 1…100), регион `snippet:validator` на нём; GET `/orders` — новый файл `Shop.Api/Endpoints/FindOrdersEndpoint.cs`. Это и пример к Н-4: query string GET привязка не проверяет, страницу без `page` (0) отвечает валидатор. `Shop.WithoutKoto` отвечает так же (тот же код и поле), поэтому поведенческие тесты идут против обеих реализаций | `Shop.Tests/FindOrdersTests.cs` (правила валидатора), `ShopScenarioTests.Orders_are_found_page_by_page_and_by_status` (через конвейер), `ShopBehaviour`: `Orders_are_found_page_by_page_the_newest_first`, `A_page_out_of_range_names_the_parameter` ×4 (400, одна ошибка, поле `page`/`pageSize`, коды `validation.greater-than-or-equal.failed` / `validation.inclusive-between.failed`) для обеих реализаций; карта Shop: раздел `FindOrdersQuery` с двумя строками валидатора |
| review3-core Н-7, часть 2 (`ForField` на отказе агрегата → 400) | **Не решено — развилка владельца**, ниже | — |
| review3-runtime мелочь 11: одинаковый `InstanceId` у двух планировщиков | **Исправлено.** `SchedulerId` = имя хоста + случайная часть (`{MachineName}-{Guid:N}`) вместо `AUTO` (имя хоста + тики). Кластер Quartz по-прежнему видит узел по имени хоста | `InstanceIdTests.Two_clustered_schedulers_of_one_process_get_their_own_instance_ids` (без БД, детерминированно); `ClusteredJobStoreTests` на Postgres зелёные |

## Ломающие изменения

**Koto.Testing — `InMemoryRepository<TAgg, TId>.All` replaced by `Where(predicate)`.** `All` copied every stored
aggregate into the unit of work; `Where` copies only the matches.

```csharp
// Before
public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default) =>
    Task.FromResult(All.Any(customer => customer.Email == email));

// After
public Task<bool> IsRegisteredAsync(Email email, CancellationToken ct = default) =>
    Task.FromResult(Where(customer => customer.Email == email).Any());
```

The predicate runs on the committed copy for aggregates the unit of work has not read: it must only read.

**Koto.Testing — the domain map has new content.** Commands list what their domain events set off in the same
transaction, events name their handlers, entities have a section, facts show their constructor and their `bool`
conditions, a static factory of errors is no longer a service. Run the tests once and commit the rewritten
`docs/domain-map.md`.

**Koto.Testing — `Koto.Testing.Assertions` is an implicit using.** A project with `<ImplicitUsings>enable</ImplicitUsings>`
that references the package gets `global using Koto.Testing.Assertions;`. An explicit `using` stays valid; nothing to change
unless a project declares its own types with the same names as the assertion types (`ResultAssertions<T>`, …).

**Koto.Scheduling — the clustered scheduler id.** `UseJobStore` sets `quartz.scheduler.instanceId` to
`<host name>-<random>` instead of `AUTO`. No code change; with `AUTO` the id already changed on every start, so the
cluster recovers a stopped node the same way.

## Что поменять в скилле

- `domain-as-spec.md:209`: строку «`using Koto.Testing.Assertions;` gives `Should()` on results and aggregates,
  `using AwesomeAssertions;` on the rest» — удалить (пространство подключает пакет; скилл и так требует implicit usings).
- `domain-as-spec.md:211`: тестовые часы — сниппет `koto/test-clock` (с `Advance`) вместо однострочника без `Advance`;
  тогда пример сценария ниже (`clock.Advance(…)`) пишется по рецепту.
- Карта (`domain-as-spec.md:227`): «operations with their refusals and events, domain services» →
  «…, entities and facts with their conditions, what each command's domain events set off in its transaction».
- Где у скилла описано хранилище в памяти и запросы репозитория (`dotnet-service.md:294`, тесты): дополнительный запрос
  `Where(predicate)`, не `All`.
- probe3-a Н5, по строке: пример сущности внутри агрегата (`sealed class Loan : Entity<ReaderId> { internal Loan(ReaderId
  reader, …) : base(reader) … }`); VO в `details` ошибки — свойство ошибки примитивного типа (`decimal Rubles`), потому что
  `details` — это JSON для клиента; хендлер без `await` — тело в синхронном методе и `Task.FromResult(Decide(command))`,
  а не `Task.FromResult<AppResult<Guid>>` в каждой ветке.
- Валидатор (`dotnet-service.md:115-125`, конвенция 11 в `SKILL.md:120`, строка `MustBePresent()` в `error-model.md:63`).
  Сниппет `koto/validator` теперь `FindOrdersValidator`; блок кода в `dotnet-service.md:119-123` заменить им (там он
  скопирован без маркеров). Предлагаемый текст вокруг:
  «A value the domain checks is parsed once, in the handler (`Email.Create(command.Email)` + `.ForField`): the
  application layer creates the value object and returns its refusal. A validator is only for what never reaches the
  domain — the paging or the filter of a query. A GET's query string is not checked by binding (a `page` left out is
  `0`), so a query with paging has a validator:» + сниппет. Конвенция 11: «A validator is for what never reaches the
  domain: paging and filters of a query (`GreaterThanOrEqualTo`, `InclusiveBetween`), an optional value the handler
  does not parse (`MustBeValueObjectOrNull`), `Must(…).WithErrorCode(…)`»; `MustBePresent()` из примеров конвенции убрать
  (тип выражает обязательность, строгая привязка отвечает раньше; правило остаётся в пакете для запросов не из HTTP).
- Корневой `README.md`: абзац перед сниппетом валидатора я поправил сам (одна фраза: «A validator checks only what never
  reaches the domain, such as the paging of a query (a GET's query string is not checked by binding)»).
- Решение 5(г) — не моё (интегратор).

## Расхождения

- **`IDomainEventHandler<T>` ещё не в `Koto.Application`.** Карта ищет контракт по полному имени
  `Koto.Application.IDomainEventHandler``1` и метод — через карту интерфейса, сигнатура ей не важна. Фикстура
  `tests/Fixtures/Points/IDomainEventHandler.cs` объявляет заглушку по эскизу ADR-040 §3.1
  (`Task<AppResult> HandleAsync(TEvent, CancellationToken)`). **После слияния events-one-road этот файл удалить**: иначе
  CS0436 (тип объявлен и в исходнике, и в сборке) — при `TreatWarningsAsErrors` это ошибка сборки. Больше ничего менять не
  нужно, если интерфейс останется generic с одним параметром в `Koto.Application`; при переименовании — поправить
  константу `DomainEventHandler` в `src/Koto.Testing/Inspection/Behavior.cs`.
- **Порядок обработчиков.** Карта перечисляет обработчики одного события по имени типа (ordinal). ADR-040 §3.3 требует
  детерминированного порядка, но какого — решает events-one-road. Если рантайм выберет другой (например, порядок
  регистрации), карта покажет другой порядок, чем исполняется; предлагаю тот же — по имени типа.
- **Что карта не видит.** Обработчик в сборке, которую не передали в `DomainMap.Describe`, не показан; вызовы через
  интерфейс (репозиторий) не прослеживаются, как и раньше. «changes» — это агрегаты, чьи операции вызывает обработчик;
  `repository.Add(newAggregate)` без операции не показан.
- Пример ADR-040 в `samples/Shop` (новые файлы events-one-road) перепишет `samples/Shop/docs/domain-map.md` — блок
  «In the same transaction» появится у команды; это ожидаемо, файл коммитит events-one-road или интегратор.

## Развилки для владельца

### Н-7 (review3-core), часть 2. `ForField` на отказе агрегата меняет статус

**Часть 1** решена владельцем (см. таблицу выше).

**Часть 2.** `RegisterCustomer.cs:24`: `registered.Errors.ForField(nameof(command.Email))` на отказе агрегата
превращает `shop.customer.staff-address` из 422 (правило) в 400 (плохой запрос) — карта показывает `| 400 | email |`.

| Вариант | Что меняется | Плюсы | Минусы |
|---|---|---|---|
| А. Строка в конвенции 11 скилла: «`ForField` на отказе агрегата делает ответ 400» | Только скилл | Ничего не ломает; агент знает цену | Правило «поле → 400» остаётся неочевидным |
| Б. Классификатор: поле меняет статус только для общих кодов формы (`general.*`, `validation.*`) и кодов `*.blank`/`*.too-long`…; доменный код с полем сохраняет свой класс | `ErrorHttpStatus` (Koto.Domain, не моё) | Поле только «подсвечивает», статус несёт код | Ломающее изменение статусов; граница «код про форму» размыта |
| В. В эталоне не привязывать отказ агрегата к полю | `RegisterCustomer.cs` | Эталон не показывает спорный приём | Клиент теряет подсветку поля для «служебного адреса» |

## Чужие файлы

- `src/Koto.Testing/Fakes/InMemoryUnitOfWork.cs` (владелец events-one-road): заменены `InMemoryUnitOfWork.All(Type)` на
  `Where(Type, Func<object, bool>)` и `InMemoryRepository.All` на `Where(predicate)` — это находка probe3-a Н2, которую бриф
  отдаёт мне. Правка локальна (два метода и XML-док класса); при слиянии с раздачей событий в `CommitAsync` конфликтов по
  строкам не жду.
- `Koto.slnx`: добавлен проект фикстуры `tests/Fixtures/Points`.
- `samples/Shop.Behaviour.Tests/ShopBehaviour.cs` (ответы в тестах Shop — api-answers): добавлен раздел «Finding orders»
  перед «Helpers». Успешный ответ читается через `reply.Result` (конверт) — после ADR-041 (успех без конверта) api-answers
  поправит этот тест вместе с остальными; ошибки читаются так же, как в соседних тестах.
- `samples/Shop.WithoutKoto/**` (владельца в раунде нет): GET `/orders` с той же пагинацией, `PagingRuleBrokenException`,
  `Orders.FindAllAsync` — чтобы общие поведенческие тесты шли против обеих реализаций.
- `README.md` (корень): сниппет `koto/validator` (sync-snippets) и одна фраза перед ним.
- `tests/Fixtures/Points/IDomainEventHandler.cs` — временная заглушка контракта events-one-road (см. «Расхождения»).
- Предложение для владельца `Fakes/**`: `FakeRepository<TAgg, TId>` (38 строк) — второй способ сделать то же, что
  `InMemoryRepository` над `new InMemoryUnitOfWork()`: в одной единице работы добавленный агрегат находится и без коммита.
  По правилу «второй способ — повод удалить один» его стоит удалить (тест хендлера:
  наследник `InMemoryRepository<Order, OrderId>` над `new InMemoryUnitOfWork()`, как `Orders` в `ShopScenarioTests`). Решать
  events-one-road или владельцу; эталон (`CancelOrderTests`) пока на `FakeRepository` — его `FindAsync` бросает
  `NotSupportedException` («Cancelling an order finds no orders»): у `IOrderRepository` появился запрос, а `FakeRepository`
  `Where` не умеет.

## Что удалено

- `InMemoryRepository.All` (заменён `Where`), `InMemoryUnitOfWork.All`.
- Дубль тестовых часов в `samples/Shop/Shop.Tests/CancelOrderTests.cs`.
- `PlaceOrderValidator` (и его `MustBePresent()` на ненулевом списке) из `samples/Shop`.
- Шесть пересылок `DomainMap` → `Behavior` (`IsAggregate`, `IsEventSourced`, `IsValueObject`, `Factories`, `Operations`,
  `IsCompilerGenerated`) — теперь `using static`.
- Методы, возвращающие ошибку, больше не считаются операциями (строки карты для фабрик ошибок).

Строки `src` (`*.cs`) по моему владению — `src/Koto.Testing/**` без `Fakes/**` и `src/Koto.Scheduling/**`:
**3 143 → 3 268 (+125)**. Рост — новая функция карты из ADR-040 §3.7 (цепочка обработчиков, сущности, условия фактов:
`Behavior.cs` +~60, `DomainMap.cs` +~65). `Fakes/**` (чужие, Н2): 441 → 456 (+15, документация примера запроса в XML).
Плюс `src/Koto.Testing/build/Koto.Testing.props` (7 строк, не `.cs`). Сократить без потери функции в моём владении не
нашёл; заметная экономия рядом — удаление `FakeRepository` (−38, чужой файл) и `DomainEvents.ShouldSurviveTheQueue`
(−~240, events-one-road).

## Проверка

- `dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок.
- `Koto.Testing.Tests` 153/153 (+1 пропущенный, как было), `Koto.Scheduling.Tests` 17/17 (Postgres в Testcontainers),
  `Shop.Tests` 44/44, `Shop.Behaviour.Tests` 51/51, `Koto.Testing.Integration.Tests` 9/9.
- `python3 scripts/sync-snippets.py --check` — чисто.
- Пакеты для проверки props собраны с версией `0.0.0-maptest1` в изолированный `globalPackagesFolder` (scratchpad).
  Контейнеры Testcontainers сняты (Ryuk); чужие контейнеры не трогал.
