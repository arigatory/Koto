# Koto — Plan Index

Детальные планы пакетов: `docs/packages/`
Принципы: `docs/principles/`

---

## История релизов

- **v0.5.0-preview.12** — **модели чтения в транзакции команды и условный GET**. Два дополнения, ничего не ломают.
  Спецификация: `docs/packages/17-read-models-conditional-get.md`, решения ADR-045 и ADR-046, раздел руководства
  «From 0.5.0-preview.11 to preview.12».
  1. **Модель чтения (ADR-045, Koto.Application).** Готовый ответ запроса хранится строкой на ключ. Обработчик
     доменного события (или хендлер команды) просит обновить ключ: `IReadModels.Refresh<TProjection, TKey>(key)`.
     Коммит после последнего круга доменных событий один раз исполняет каждую запрошенную проекцию
     (`IReadModelProjection<TKey>.RefreshAsync`) со всеми её ключами, в той же транзакции; записи проекций сохраняет та
     же единица работы. Раньше строку мог обновлять только обработчик события, по разу на каждое событие. Отказ
     проекции становится ответом команды (`ReadModelRefusedException`), исключение откатывает команду. Проекция не
     меняет агрегаты и не просит обновлений: и то и другое останавливает коммит. Повтор команды после проигранной гонки
     начинает с пустого набора запросов. Логика живёт в `DomainEventDispatcher`, поэтому работает на EF Core, Marten,
     в хранилище в памяти и в единице работы, написанной руками.
  2. **Блокировка ключей.** Две команды, которые одновременно меняют разные агрегаты одного ключа, пересчитывали бы
     строку каждая без изменения другой, и вторая оставила бы строку без первого изменения. Перед проекциями единица
     работы блокирует ключи коммита до конца транзакции (`pg_advisory_xact_lock` на PostgreSQL для EF Core и Marten,
     семафоры в хранилище в памяти), в одном порядке у всех команд. Вторая команда ждёт коммита первой и читает уже её
     изменения. Ожидание ограничено двумя секундами на все ключи коммита вместе, дальше `55P03` и повтор, как у
     `LockAsync`. Новая форма
     `DispatchAsync(save, lockReadModels, ct)`; прежняя осталась для единиц работы без блокировки.
  3. **Проводка.** `AddKotoApplication` регистрирует проекции из просканированных сборок и проверяет их зависимости на
     старте; запрос незарегистрированной проекции бросает в точке запроса; хендлер запроса с `IReadModels` останавливает
     старт; запрос вне транзакции команды (звено конвейера до неё, `ToCommandAsync` консьюмера) тоже бросает. Теги спана `koto.read_models.projections` и `koto.read_models.keys`.
  4. **Koto.Testing.** `InMemoryReadModel<TKey, TModel>`: строка приходит с коммитом, откат её отбрасывает. Карта
     домена показывает, какую проекцию просит обновить обработчик или команда.
  5. **Условный GET (ADR-046, Koto.Api.AspNetCore и Koto.Api.FastEndpoints).** Успешный ответ с телом на GET получает
     слабый `ETag` (SHA-256 от тела, первые 16 байт) и `Cache-Control: private, no-cache`; запрос, который называет тег
     в `If-None-Match`, получает `304` без тела. Работает в `QueryEndpoint`, `MappedQueryEndpoint`, `ToHttpResult` и
     `ToActionResult`; в конвейер ничего ставить не нужно. В маршрутизированном GET `ToHttpResult` возвращает обёртку
     над `Ok<T>`, `ToActionResult` — наследника `OkObjectResult`. Отказы, `204` и другие методы не меняются. Выключатели: `[NoConditionalGet]` на эндпоинте, `KotoApiOptions.ConditionalGet = false` на сервис.
  6. **Пример.** `samples/Shop`: модель «заказы покупателя» (`CustomerOrdersProjection`), запрос
     `GET /customers/{id}/orders`, сценарий и тест `304`. Событие регистрации покупателя получило обработчик:
     строка модели появляется вместе с покупателем.
- **v0.5.0-preview.11** — **исправление: `LockAsync` ждёт две секунды в сумме**. Найдено после публикации
  preview.10, при разборе теста, упавшего на медленной машине CI. Документация обещала «блокировка ждёт не дольше двух
  секунд», а `lock_timeout` PostgreSQL ограничивает каждое ожидание, а не весь оператор: строку, которую по очереди
  держит много команд, оператор ждал много раз подряд. Замер (32 команды одновременно, медленная база): 584 блокировки
  из 2000 ждали дольше 2 с, самая долгая 25,9 с; дальше — таймаут команды Npgsql, ответ 500 без повтора. Теперь оператор
  блокировки EF Core и Marten идёт под `statement_timeout = 2s`, выставленным только на него; отмену оператора
  репозиторий отвечает как таймаут блокировки (`55P03`), команда повторяется как раньше. Тот же замер после правки: ни
  одна блокировка не длилась дольше 2,8 с, 175 команд из 2000 после пяти попыток ответили 409. Отмена раньше двух
  секунд (`pg_cancel_backend`) таймаутом не считается. Хранилище в памяти Koto.Testing тоже ждёт две секунды в сумме
  (раньше — по две на агрегат). Код сервисов менять не нужно. Ревизия ADR-035 от 2026-12-13, раздел руководства
  «From 0.5.0-preview.10 to preview.11».
- **v0.5.0-preview.10** — **релиз по ревью 2026-12** (`/Users/ivan/source/koto/docs/koto-review-2026-12`, отчёты
  потоков `docs/review-fixes/*.md`, ADR-029…043). Ревью проверило preview.9 пробами под нагрузкой (Postgres, Kafka,
  две реплики) и двумя проектами, написанными агентом по скиллу. Исправлено всё, что ломало обещания библиотеки,
  и правила, которые надо было помнить, превращены в механизмы: компилятор, проверку старта, однострочный тест.
  Повторное ревью кандидата (`…/koto-review-2026-12/rereview`, свежие агенты и пробы) нашло 4 блокера в новых
  механизмах; они исправлены вторым раундом до публикации (пункты 8–11, ADR-035…039). Третье ревью
  (`…/koto-review-2026-12/review3`) упростило дорогу изменения: коммитит только единица работы Koto, доменные события
  синхронные, вложенных команд нет, успех на HTTP без конверта, статус только по коду (пункты 12–16, ADR-040…043);
  пункты 2, 8–10 в части очереди доменных событий, `AutoApplyTransactions` и трансляторов этим заменены. Четвёртое
  ревью (`…/koto-review-2026-12/review4`, решения владельца 3–5 в `fix4-briefs/`) закончило одну дорогу: коммитит только
  `TransactionBehavior`, команда, которая коммитила сама, стала сагой, исходом или запросом; шаги эндпоинта и ответ на
  исход; блокировка двух агрегатов; событие без маршрута — ошибка (пункты 17–23, ревизии ADR 2026-12-12).
  Ломающие изменения во всех пакетах: `docs/migrations/0.4-to-0.5.md`, раздел «From 0.5.0-preview.9 to preview.10».
  1. **Согласованность агрегатов (ADR-029).** Токен конкуренции по умолчанию (`xmin` на Postgres, колонка `Version`
     на остальных провайдерах), изменение части агрегата проверяет токен корня; `TransactionBehavior` повторяет команду
     при конфликте (`AddTransactionBehavior(maxAttempts)`) и отвечает `general.aggregate.conflict` /
     `general.aggregate.already-exists` (409) вместо исключения (повтор и транзакция — в редакции ADR-035, п. 8); настоящая
     причина сбоя COMMIT доходит до вызывающего; прямой `SaveChangesAsync` с событиями бросает; часть агрегата без
     `AutoInclude`/owned останавливает модель; `AddKotoEFCore` не регистрирует второй DbContext. `Concurrently.SendAsync` для теста инварианта под нагрузкой.
  2. **Outbox и event sourcing (ADR-030 и его ревизия).** Доменное событие доставляется ровно один раз (раньше дважды
     в Wolverine-хендлере): одна дорога — `IUnitOfWork.CommitAsync`, под транзакцией Wolverine — собственный скрейпер
     Koto `KotoDomainEventScraper`; скрейпинг Wolverine запрещён проверкой старта. Интеграционное событие уходит
     только с коммитом (`IIntegrationEventOutbox`, EF и Marten). Оптимистичная конкуренция в Marten (`Version`).
     `DomainEventTranslator<,>` с детерминированным `EventId`. `UseKotoInProcessMessaging` — одна политика ретраев для
     Kafka и in-process. Проверка старта: событие без обработчика не теряется молча. *(Дорога доменных событий через
     outbox, скрейпер и трансляторы заменены синхронными обработчиками — п. 12.)*
     `AddKotoMarten` интегрирован с Wolverine (`AddKotoMartenWithoutOutbox` — без него), `AutoCreate.CreateOrUpdate`.
  3. **Идемпотентность и наблюдаемость (ADR-031).** Ключ идемпотентности `(потребитель, EventId)` с атомарным захватом:
     два потребителя одного события работают оба, параллельные копии на двух репликах обрабатываются один раз (таблица и
     контракт стора — в редакции ADR-037, п. 10). In-memory стор вне Development — ошибка старта. Kafka: обязательное число
     партиций, ключ записи `PartitionKey`, заголовки `traceparent`/`correlation-id`/тип. Один `CorrelationContext` в
     `Koto.Application` (копии в FastEndpoints/Messaging/Http удалены), спаны `koto.command`/`koto.query`, метрики
     `koto.requests`/`koto.errors`/`koto.messages.*`, `AddKotoObservability()` без проводки.
  4. **HTTP-клиент и планировщик (ADR-032, ADR-032a).** POST/PUT/PATCH/DELETE повторяются только с `Idempotency-Key`
     (`WithIdempotencyKey`); удалённые 5xx/429 — коды `general.remote.*` со своими классами статусов (502/503/504/429),
     транспортные сбои и тайм-ауты — результат, а не исключение; тайм-ауты 3 с / 10 с. Quartz: `UseJobStore` стартует
     и создаёт схему, кластер без двойного срабатывания, ключ задачи — `JobId`, `BatchJobBase` с keyset-пагинацией.
  5. **Поведение из кода (ADR-033).** Анализаторы `KOTO003` (формат кода ошибки), `KOTO004` («не найдено», которое
     ответит 422), `KOTO005` (`.Value` без проверки); закрыты дыры `KOTO001`/`KOTO002`. `Layers.DomainShouldNotReadTheClock`,
     `ErrorCatalog.ShouldBeCovered`, `ErrorCatalog.EnrichmentShouldBeComplete`, `Scenario`, `BeSuccess().Which`;
     карта домена v2: отказы и события операций, HTTP-статусы, таблица ответов каждой команды.
  6. **Сенсоры вместо конвенций (ADR-034).** Строгая привязка JSON (ненулевое поле обязательно → 400 с `field`);
     стартовые проверки `IKotoStartupCheck` (`ValidateKoto()` вне generic host): валидатор не на команду, валидаторы без
     behavior, `IUnitOfWork` без транзакций (`WithoutTransactions()`), зависимости хендлеров и behaviors; одна дорога
     валидации (`AddKotoValidation` только регистрирует валидаторы); коды `validation.<rule>.failed`;
     `Map<TException>` и единый ответ на исключения (`GlobalExceptionHandler` удалён, 499 для брошенного запроса);
     `DomainEvent` без `OccurredAt` и часов, `IntegrationEvent.OccurredAt` обязателен; `Errors.General.NotFound` удалён;
     результат запроса не nullable; in-memory персистентность в `Koto.Testing`.
  7. **Документация.** Скилл `koto` 0.6.0: таблица «что проверяет сборка, старт и тесты» (правило — строка с механизмом),
     рецепты воркера без ASP.NET и «правила на два агрегата»; README пакетов, `docs/principles`, гайд миграции. Скилл
     короче, чем в preview.9 (8 820 → 8 118 слов), после третьего раунда не вырос (8 115); четвёртый раунд добавил
     рецепты саги, исхода, шагов эндпоинта и цены правила двух агрегатов (8 224 → 9 164). Проверка имён скилла в CI
     (`scripts/check-skill-names.py`). Отчёты интегратора: `docs/review-fixes/docs-integrator.md`, `…-r2.md`, `…-r3.md`, `…-r4.md`.
  8. **Транзакция на время хендлера и повтор в том же scope (ADR-035, ревизия ADR-029).** Единица работы EF и Marten
     держит транзакцию БД всё время хендлера; конфликт откатывает всё (трекер, outbox Wolverine — свежий на каждый
     коммит, очередь интеграционных событий, сырой SQL) и повторяет команду в том же scope, где видно scoped-состояние
     запроса. Утечка конвертов проигравшей попытки в другие сервисы закрыта (Б1). `SaveChanges` в явной транзакции с
     событиями бросает. Метрика `koto.conflicts`, событие спана `koto.conflict`, промежуточные повторы — `Debug`.
  9. *(Заменён п. 12, ADR-036 → ADR-040.)* **Одна дорога для правила на два агрегата (ADR-036).** `DomainEventHandler<TEvent>`: `Then` — команда через
     диспетчер, `IfRefused` — компенсация, дедупликация по (обработчик, `EventId`) с отметкой в транзакции команды.
     Обработчик доменного события, который грузит агрегат и не коммитит, останавливает старт (Б3). VO с приватным
     конструктором в доменном событии переживает durable-очередь (`DomainEventJson`, тест
     `DomainEvents.ShouldSurviveTheQueue`, Б4). Wolverine-хендлер принимает `ICqrsDispatcher`; события event-sourced
     агрегатов не требуют маршрута.
  10. **Потребитель (ADR-037, ревизия ADR-042).** Отметка «обработано» в транзакции команды консьюмера (п. 13); держатель
      захвата (id конверта), продление, тихий пропуск параллельной копии; базовые классы принимают `IMessageContext`.
      Новая таблица `koto.consumed_messages`, таблица preview.9 остаётся старым репликам. `CorrelationId` удалён из
      интеграционного события (только заголовок). Чужой 400/422 без конверта — 502 `UpstreamFailed`, `RequestInvalid` удалён.
      In-memory стор блокирует старт только при наличии потребителей.
  11. **Привязка, старт, анализаторы, карта, хранилище (ADR-038, ADR-039).** `T?` необязателен и без `= null`; `null`
      в элементах коллекций и ненулевые `init`-свойства — 400; сломанное тело — всегда `general.request.malformed`;
      query string FastEndpoints не требуется в теле; `ApplyKotoDefaults` удалён (конфигуратор хоста идёт после Koto).
      Стартовые проверки читают конструкторы, а не строят хендлеры; порядок behaviors проверяется; провал запоминается.
      KOTO005 понимает `Combine`, паттерны, `switch`, LINQ — `#pragma` в Shop удалён; KOTO003/004 без ложных
      срабатываний. Один классификатор статусов `ErrorHttpStatus` для API и карты; карта: строка привязки, доменные
      сервисы, верные поля `ForField`. `ShouldBeCovered` считает только выполняемые тесты, `Scenario.Fails` ищет среди
      всех ошибок. Хранилище в памяти Koto.Testing ведёт себя как база (копия на единицу работы, конфликт версий,
      откат); `Shop.Api` не ссылается на Koto.Testing; в Shop хендлер разбирает почту один раз (валидатор удалён).
  12. **Доменные события в транзакции команды (ADR-040).** `IDomainEventHandler<TEvent>` исполняется в коммите единицы
      работы EF Core, Marten, хранилища в памяти и рукописной (`DomainEventDispatcher`), кругами до десяти; отказ
      обработчика — отказ команды; в outbox только интеграционные события, их публикует обработчик доменного события.
      Удалены `DomainEventHandler<TEvent>`, `DomainEventTranslator<,>`, `DomainEventJson`, скрейпер Koto,
      `DomainEvents.ShouldSurviveTheQueue`. `[NotPublished]` → `[NoHandler]` (наследуется; проверяются и события ES-агрегатов,
      доменные сборки — из типов, которые называют обработчики и репозитории). Пример Shop: лимит открытых заказов
      покупателя и объявление отмены интеграционным событием.
  13. **Одна дорога (ADR-042).** Коммитит только единица работы Koto: хендлер Wolverine с хранилищем — ошибка старта,
      `AutoApplyTransactions`/`[Transactional]` не нужны, хендлеры Koto исключены из обнаружения Wolverine. Консьюмер —
      `ToCommand`, отметка «обработано» в транзакции команды (EF и Marten одинаково), отказ — ответ, конфликт и
      `IsTooEarly` — повтор. Команда не отправляет команду (`NestedCommandException`). Удалены `WithoutTransactions()`,
      `IUnitOfWork.CurrentTransaction`, `IEventSourcedRepository.SaveAsync`, `TransactionOf`. Порог медленной
      транзакции: Warning и гистограмма `koto.transaction.duration` (500 мс). Marten вне Development схему не меняет,
      а проверяет на старте (`ApplyAllDatabaseChangesOnStartup()` — одной строкой); служебные таблицы создаются сами.
  14. **Датчики хендлера (ADR-043).** `KOTO006` (ошибка: вложенная команда), `KOTO007` (предупреждение: HTTP в
      транзакционной команде), `KOTO008` (предупреждение: второе соединение); KOTO005 понимает `else if`, `bool`, `?.`
      и ловит перезапись после проверки.
  15. **HTTP-успех без конверта (ADR-041).** Успех — сам результат (200) или 204; отказ — прежний конверт; ответы не от
      эндпоинта (401/403/404/405/415/429) — тоже конверт, `UseKotoExceptionHandler()` → `UseKotoErrorResponses()`;
      `ServiceHttpClient` читает обе формы, конверт ответа не от эндпоинта — по статусу. Строгая привязка: тело `null`,
      значения словарей, GET в FastEndpoints; `validation.binding.failed` больше нет. `ResultShapes.ShouldNotLookLikeTheEnvelope`.
  16. **Статус только по коду (ревизия ADR-026 §3.5).** `ErrorHttpStatus.Of(code)` без `boundToField`: 400 — запрос не
      понят (`general.*`, `validation.*`), отказ домена с полем — 422. Карта домена: цепочка обработчиков в транзакции,
      сущности, условия фактов; `InMemoryRepository.Where` вместо `All`; `Koto.Testing.Assertions` — implicit using;
      Quartz `instanceId` уникален в процессе. Эталон: `FindOrdersQuery` с валидатором пагинации вместо `PlaceOrderValidator`.
  17. **Коммитит только `TransactionBehavior` (решения владельца 2, 5.6, C9; ревизия ADR-042).** Маркер команды, которая
      коммитит сама, удалён; `IUnitOfWork.CommitAsync` из хендлера или обработчика доменного события во время команды —
      исключение на EF, Marten и в памяти (`CommandTransaction.EnsureTheCommandCommits`); Marten
      `session.SaveChangesAsync()` во время команды — исключение. Команда, которая ничего не пишет, — запрос. Таблица
      восьми случаев «было → стало» — в руководстве миграции. Проба saga-probe: дорога для саг (намерение → событие →
      консьюмер с внешним вызовом → команда исхода) проходит `kill -9` без двойного холда; срок намерения закрывает
      задача по расписанию, очередь ошибок — оповещение (без нового API).
  18. **Консьюмер (решения 5.1–5.3).** `ToCommandAsync` вместо `ToCommand`: внешний вызов до команды, отметка
      «обработано» только у возвращённой команды, коммит внутри — исключение; консьюмер находится по базовому классу;
      клиент `AddServiceHttpClient` в обработчиках Wolverine без обхода service location; датчик
      `CompileWolverineHandlersOnStart` в Koto.Testing.Integration; политика повторов Koto ставится последней; проверка
      хранилища видит все методы, middleware и сервис-локатор; сбой коммита команды консьюмера — одна строка `Error`.
  19. **Событие без маршрута (решение 4).** Интеграционное событие без консьюмера и топика — ошибка старта и исключение
      коммита; сбой `CommitAsync` — откат и забытая попытка на всех хранилищах; Marten — незарегистрированный тип
      документа — исключение в любом окружении; блокер Marten (транзакция оставалась открытой после отказа обработчика)
      исправлен.
  20. **Форма эндпоинта (A1, A3; ревизия ADR-041, ADR-040).** `CheckAsync`/`AfterAsync` у всех форм команды; исход
      команды (`Outcome`) и `CommandEndpoint<TCommand, TOutcome, TResult>` с `Answer`; `NoBody` для 204; Minimal API и
      MVC — `answer:`; анализаторы `KOTO009`/`KOTO010` (строго: абстрактный промежуточный исход не считается);
      `BeRefusalWith<T>` засчитывается `ShouldBeCovered`; карта видит эндпоинт. `IDomainEventHandler<TEvent>` без `in`,
      обработчик базового события — ошибка старта. Эталон Shop: промокод с исходом. Форма проверена на шести
      эндпоинтах Identity без своего базового класса.
  21. **Два агрегата (решения 6, B4–B6, 12; ревизия ADR-035).** `IRepository.LockAsync` / `IEventSourcedRepository.LockAsync`
      (EF на PostgreSQL, Marten, двойник в памяти блокирует по-настоящему), `lock_timeout` 2 с только внутри
      `LockAsync`; три датчика-исключения; попыток по умолчанию 5; `55P03` — конфликт; 1103 «ждала строку», 1104
      «сдалась» с подсказкой; строки EF о проигранных гонках — `Debug`. Замер: без блокировки 11–15 % отказов при 3
      попытках, с блокировкой 0 при 50 и 200 параллельных.
  22. **Датчики и статусы (A2, B7, 3b, 3c, C10, решения 10, 11, 13).** Датчик исходящего HTTP в транзакции команды
      (Koto.Observability, Warning 1110 раз в минуту на команду, метод и хост, `koto.transaction.http_calls`), 1102 по
      фактам попытки, без датчика — «вызовы не считаются»; строгая привязка вне тела в Minimal API и MVC; точные коды
      библиотеки (405/415/500/503, `general.server.failed`, `general.response.empty`/`general.remote.unknown-error` 502);
      `ServiceHttpClient` читает успех только как результат.
  23. **Koto.Testing (решение 3a).** `FakeRepository` и `FakeIntegrationEventPublisher` удалены: тест хендлера — на
      `InMemoryRepository` над `InMemoryUnitOfWork`, который сам outbox (`InMemoryStore.Published`); карта: обработчики
      в порядке исполнения и только точного типа, числа сущностей; KOTO005 в дереве выражений подсказывает метод
      восстановления, KOTO008 видит контекст read-модели рядом с репозиторием.

  Пятое ревью (`…/koto-review-2026-12/review5`, задание владельца `fix5-briefs/owner-round5.md`, решения раунда —
  `round5/decisions.md`; отчёты `docs/review-fixes/r5-*.md`):
  24. **Сага и перевод (ADR-044; пример `samples/Bonus`).** То, что другая сторона могла уже отдать клиенту, у себя
      возвращается только после подтверждённой отмены. Три вида эффекта (удержание; зачисление с отменой по ключу; без
      отмены), задача по состоянию в базе — гарантия и единственные часы, отказ партнёра — только 4xx с кодом из списка.
      Один рецепт перевода: агрегат `Transfer` с id от клиента, повтор отвечает тем же успехом. Шаг саги без ответа
      партнёра не повторяется и не уходит в мёртвые письма (правило сервиса `Discard()`). Рецепт в скилле собран из
      сниппетов примера.
  25. **Одна команда и один коммит на сообщение (ревизия ADR-042).** Отметку «обработано» получает только коммит
      попытки команды консьюмера; любой другой коммит в потоке консьюмера — исключение; шаг сообщения не идёт внутри
      шага. Состояние потока команды — один объект в одном `AsyncLocal` (2 936 → 2 752 Б на транзакционную команду).
      1104 называет ключ дубликата; строки 2014/2015 говорят, что дальше решает политика повторов.
  26. **Датчик в точке записи (ревизия ADR-042).** Сохранение `KotoDbContext` и сессии Marten в потоке хендлера
      Wolverine вне транзакции команды — исключение; так же отказывает хранилище в памяти. Стартовая проверка читает
      ключевые регистрации и `IEnumerable`/`Lazy`/`Func`.
  27. **Стартовые проверки и двойник в памяти.** Обработчик события, от которого наследуются другие, и обработчик
      запроса с `IUnitOfWork` останавливают старт. Повторный `Add` в хранилище в памяти отвечает как PostgreSQL (23505 →
      повтор команды); EF Core не пишет `Error` о нарушении уникального ключа, которое Koto повторяет.
  28. **Тесты репозитория.** Запуск общего контейнера повторяется; без Docker — одно понятное падение на сборку; тесты
      FastEndpoints не поднимают хосты параллельно.

- **v0.5.0-preview.9** — **исправление: хендлер Wolverine в сервисе на Marten уходил в error queue**. Найдено при
  переводе RBG (Wallet: `MeetupCancelledConsumer`, `MeetupCompletedConsumer`). Исправление preview.6 покрыло только
  EF Core: Marten регистрирует `IDocumentSession` фабрикой, и Wolverine 6 отказывался строить хендлер с
  `IEventSourcedRepository<,>`. `AddKotoMarten` говорит Wolverine брать сессии Marten из области хендлера — у
  репозитория и `IUnitOfWork` одна сессия. Тест: хендлер Wolverine с репозиторием и `IUnitOfWork` в хосте с Marten.
  `Koto.EventSourcing.Marten` ссылается на WolverineFx. Ничего не ломает.

- **v0.5.0-preview.8** — перенос PR #5 и #6 (через #7) на текущий `main`. Оба изменения найдены в проекте
  Repro. Не breaking.
  1. `Koto.Infrastructure.EFCore`: **`AddKotoEFCoreWithoutOutbox<TContext>()`** для сервиса без Wolverine. Раньше
     единственная готовая регистрация (`AddKotoEFCore`) требовала Wolverine, и сервис без доменных событий писал руками
     `AddDbContext`, проброс `KotoDbContext`, `IRepository<,>` и собственный `IUnitOfWork`, хотя
     `EfCoreUnitOfWork<TContext>` уже умел работать без outbox. Новый метод регистрирует всё одним вызовом (TryAdd —
     свой `IUnitOfWork` потребителя побеждает); при первом поднятом доменном событии `CommitAsync` бросает исключение —
     это сигнал подключать Wolverine, события не теряются молча.
  2. `Koto.Api.FastEndpoints`: **команда, все поля которой приходят из маршрута, не требует тела.**
     `POST /signals/{signalId}/approve` с `record ApproveSignalCommand(Guid SignalId) : ICommand` без тела отвечал 415:
     FastEndpoints по умолчанию требует `application/json` для POST/PUT/PATCH. Теперь `ApplyKotoDefaults` снимает это
     требование, если каждое записываемое свойство запроса совпадает с параметром маршрута во всех маршрутах эндпоинта
     (`{id}`, `{id:guid}`, `{id?}`, `{*path}`). Если есть хоть одно свойство вне маршрута, поведение прежнее.
     Дополнение к ADR-008.

- **v0.5.0-preview.7** — **исправления `Koto.Testing` и места порта**. Найдено при переводе RBG.
  - `IEventSourcedRepository<,>` перенесён из `Koto.EventSourcing.Marten` в `Koto.Application` (как `IRepository`,
    ADR-005): хендлер event-sourced агрегата заставлял слой приложения ссылаться на Marten, и
    `Layers.ShouldNotReference(app, Layers.Infrastructure)` ложно падал на правильно написанных сервисах.
  - `DomainMap` терял nullable у ссылочных типов: `Email? email` показывался как `Email email`. Теперь типы
    читаются из nullable-аннотаций — у параметров, свойств событий и запросов, возвращаемых значений.
  - Документация: Kafka-потребитель (`IntegrationEventConsumerBase<T>`) — адаптер Wolverine, его место в
    инфраструктурном/хост-проекте, а не в сборке сценариев.
  **Breaking:** `using Koto.EventSourcing.Marten;` → `using Koto.Application;` для `IEventSourcedRepository`.

- **v0.5.0-preview.6** — **исправление: сервис с Marten и Wolverine не запускался**. Найдено при переводе RBG.
  Koto ставил Marten 9.58 (Weasel 9) рядом с WolverineFx 5.39 (Weasel 8); в одном процессе — `TypeLoadException`
  на `Weasel.Core.IAdvisoryLock`. Тесты Koto не поднимали оба пакета вместе и этого не видели.
  - WolverineFx 6.66.1 и Marten 9.64.0 — обе на Weasel 9. Новый тест `MartenWithWolverineTests` поднимает Marten
    и durable outbox в одном хосте (на старых версиях он падает).
  - `WolverineFx.RuntimeCompilation` теперь зависимость `Koto.Messaging.Wolverine` и `Koto.Infrastructure.EFCore`:
    без него Wolverine 6 не компилирует хендлеры.
  - Хендлер Wolverine с `IRepository` и `IUnitOfWork` не собирался (Wolverine 6 запрещает service location), а
    после разрешения репозиторий и `IUnitOfWork` получали **разные** экземпляры контекста — агрегат молча не
    сохранялся. `AddKotoEFCore` берёт `TContext` и `KotoDbContext` из области хендлера (один экземпляр);
    `EfCoreUnitOfWork` больше не принимает `IServiceProvider` (outbox — через `IEnumerable<IDbContextOutbox>`).
  - Настройки JSON Kafka-контрактов: `ContractJson` — метод, новый экземпляр на эндпоинт (Wolverine 6 замораживает
    переданные настройки, второй эндпоинт падал с «read-only»).
  **Breaking:** сервис, ссылающийся на WolverineFx напрямую, переходит на 6.x; `WolverineOptionsExtensions.ContractJson`
  — метод, а не поле; конструктор `EfCoreUnitOfWork` принимает `IEnumerable<IDbContextOutbox>`.

- **v0.5.0-preview.5** — **исправление: запрос без обязательного списка давал 500**.
  `POST /orders` без поля `lines` в эталонном примере отвечал `500 general.server.internal-error`: `Result.Traverse`
  падал на `null`, а магазин без Koto отвечал `422`. Поведенческого сценария не было, поэтому реализации разошлись
  незаметно. `ListMustContainNumberOfItems` тоже падал на `null`.
  - Новое правило `MustBePresent()`: пропущенное значение, которое не является value object (список строк,
    вложенный объект), — `general.value.is-required` с именем поля, тот же код, что у `MustBeValueObject`.
  - `ListMustContainNumberOfItems` не падает на `null` и не считает отсутствующий список: обязательность говорит
    только `MustBePresent()`, двух ошибок на одно поле нет.
  - Пример: `PlaceOrderValidator` с `RuleFor(x => x.Lines).MustBePresent()`; обе реализации отвечают одинаково
    (`400 general.value.is-required`, поле `lines`), сценарий добавлен.
  Ничего не ломает.

- **v0.5.0-preview.4** — **фабрика разбирает, обязательность — не её дело**
  (ревизия [ADR-009](adr/ADR-009-fluent-validation-must-be-value-object.md)). Примеры и сама библиотека учили
  неверному: `Email.Create` возвращал `EmailIsRequired`. Фабрика value object — это разбор: она отображает все строки
  в допустимые значения либо в причину отказа; нужна ли почта, зависит от того, кому она нужна.
  **Breaking change:** `MustBeValueObject` больше не передаёт фабрике отсутствующее значение (`null`) — он сам
  сообщает `general.value.is-required` с именем поля. Необязательность пишется в валидаторе явно:
  новый метод `RuleFor(x => x.Phone).MustBeValueObjectOrNull(Phone.Create)` — «может отсутствовать, но если есть,
  должно быть допустимым» (работает и для `int?`); `!` у nullable-свойства больше не нужен. Фабрики принимают ненулевое
  значение и не возвращают «обязательно».
  **Пример и документация:** у `Email` появилась собственная логика (`Domain`, `BelongsToStaff`) и правило,
  которое ею пользуется (`StaffCannotRegisterAsCustomers`); `EmailIsRequired` и правило длины удалены;
  `ProductIsRequired` → `OrderLineHasNoProduct` (ошибка названа по владельцу правила); фрагменты для документации
  стали меньше и могут вкладываться; ответ об отказе (`reply/late-cancellation`) — файл, который сценарий сверяет
  с настоящим ответом обеих реализаций. Сценариев стало семнадцать.

- **v0.5.0-preview.3** — **гарантии компилятора**
  ([ADR-028](adr/ADR-028-result-analyzers.md)). Два правила модели ошибок перестали держаться на документации.
  Руководство: раздел «From 0.5.0-preview.2 to preview.3» в [docs/migrations/0.4-to-0.5.md](docs/migrations/0.4-to-0.5.md).
  **Breaking changes** (ничего не удалено, но существующий код перестаёт собираться):
  1. **`KOTO001` — результат отброшен.** `order.Cancel(reason, now);` и `await dispatcher.SendAsync(command, ct);`
     отдельной инструкцией — ошибка компиляции. Результат возвращают, проверяют или сбрасывают явно: `_ = …`.
  2. **`KOTO002` — `FirstError` возвращён как отказ.** `return x.FirstError;` → `return x.Errors;`.

  **Как устроено:** анализатор (`src/Koto.Analyzers`, `netstandard2.0`, Roslyn 5.0.0) лежит внутри
  `Koto.Domain.nupkg` и не является зависимостью; зависимости между пакетами Koto пропускают анализаторы,
  поэтому проверки получает любой проект со ссылкой на любой пакет Koto. Репозиторий проверяет сам себя:
  в `src` и `samples` срабатываний не было, в тестах исправлено 23 места.

- **v0.5.0-preview.2** — **простота счастливого пути и гарантии «код домена = спека»**
  ([ADR-027](adr/ADR-027-simple-happy-path.md), ревизии ADR-007, ADR-015, ADR-018). Поводом стало ревью на восьми
  сервисах-потребителях: строительных блоков хватает, не хватало гарантий и простоты в примерах.
  Руководство: раздел «From 0.5.0-preview.1 to preview.2» в [docs/migrations/0.4-to-0.5.md](docs/migrations/0.4-to-0.5.md).
  **Breaking changes:**
  1. **Результат без `Unit`.** `Result` и `AppResult` — самостоятельные типы для операций без значения:
     `public Result Cancel(...)` … `return Result.Ok;`; `ICommandHandler<TCommand>` и
     `ICqrsDispatcher.SendAsync(ICommand)` возвращают `Task<AppResult>`. Тип `Unit` удалён.
     Успех без значения записывается одним способом: `Result.Ok` / `AppResult.Ok`
     (`Result.Success()` и `AppResult.Success()` удалены).
  2. **`EventSourcedAggregateRoot<TId>` и `IEventSourcedAggregate` — в `Koto.Domain`.** Доменный проект
     с event-sourced агрегатом больше не ссылается на Marten.
  3. **`Koto.Testing`:** удалены `AggregateTestFixture`, `AggregateAssertions`, `IAggregateApply` (ими не
     пользовался ни один потребитель) и `FakeIntegrationEventPublisher.GetPublishedEvents<T>()`
     (то же даёт `PublishedEvents.OfType<T>()`).
  4. `ServiceHttpClient.ReadResultAsync<Unit>` → `ReadResultAsync` (возвращает `Result`).
  5. **Обогащение ошибок.** `Enrich()` без аргументов удалён — его работу делает неявная конверсия.
     `Enrich(map)` заменён типизированным `Enrich<TError>(fuller)`:
     `joined.Errors.Enrich<MeetupFull>(full => new MeetupFullWithAlternative(full, alternative.Id))` —
     названная ошибка заменяется более полной, остальные проходят как есть. Конструктор `EnrichedError`
     стал защищённым (нужен производным записям); обернуть ошибку вручную — `EnrichedError.From(error)`.
  6. **`Koto.Messaging.Wolverine`:** удалён `IdempotencyMiddleware` — второй способ дедупликации рядом с
     `IntegrationEventConsumerBase<TEvent>` (документация требовала выбирать один из двух); тестов и
     потребителей у него не было.
  7. **Зависимости:** `Koto.EventSourcing.Marten` больше не тянет `OpenTelemetry.Api`, `Koto.Testing` —
     `xunit.abstractions` (обе не использовались).

  **Принцип релиза — ничего лишнего.** До 1.0 совместимость не держим: синонимов, `[Obsolete]`-заглушек и
  форвардеров нет, устаревшее удаляется, а изменение записывается здесь и в руководстве миграции.

  **Новое (не ломает):**
  - Доменный исход входит в `AppResult` неявно: `return new OrderNotFound(id);`, `return x.Errors;`,
    `return order.Cancel(reason, now);`. Глагол — `ForField` или `Enrich<TError>` — нужен, только когда
    хендлеру есть что добавить.
  - `Koto.Testing`: `BeFailureWith<TError>()` / `HaveError<TError>()`; `aggregate.Should().HaveRaised<TEvent>()`,
    `NotHaveRaised`, `HaveRaisedNothing`; `Given.History<T>(events)`; `Layers.DomainShouldBePure` /
    `DomainNamespaceShouldBePure` / `ShouldNotReference` + `Layers.Infrastructure`; `DomainMap.Describe` /
    `ShouldBeUpToDate`; `FakeRepository` больше не `sealed`.
  - Ранние ошибки: `ICommand<Result<T>>` и `AddTransactionBehavior()` без `IUnitOfWork` останавливают приложение
    на старте (`Koto.Application` зависит от `Microsoft.Extensions.Hosting.Abstractions`).
  - `ErrorDetails`: `StronglyTypedId` в ошибке уходит на провод своим значением.
  - `samples/Shop` — эталонный сервис; `samples/Shop.WithoutKoto` — тот же сервис без Koto; одни и те же
    13 HTTP-сценариев проходят на обоих. Сниппеты README и скилла копируются из примера
    (`scripts/sync-snippets.py`, CI проверяет `--check`).
  - Скилл: новый справочник `references/domain-as-spec.md`.
  - Комментарии и XML-документация во всех пакетах — на английском.

  **Исправлено:**
  - Пустое тело успешного ответа в `ReadResultAsync<T>` давало `InvalidCastException`, теперь —
    `HttpErrors.ResponseEmpty`.
  - `Koto.Api.FastEndpoints`: **команды и запросы без свойств** как модель запроса.
    Раньше `QueryEndpoint<GetHealthQuery, HealthDto>` с `record GetHealthQuery : IQuery<HealthDto>` отвечал 500
    (`general.server.internal-error`) на первый же запрос: биндер FastEndpoints отвергает DTO без публичных свойств, причём
    не при старте, а в рантайме, до вызова хендлера. Тест `Unhandled_exception_returns_500_envelope` этого не замечал —
    он ждал 500 и получал его по другой причине; теперь он проверяет, что диспетчер был вызван.
    `UseKotoFastEndpoints()` / `MapKotoFastEndpoints()` включают `AllowEmptyRequestDtos` и снимают требование
    `Content-Type: application/json` с эндпоинтов, чей запрос не имеет свойств (`POST /reset` без тела → 200).
    Новое публичное API: `Config.AllowParameterlessRequests()`, `KotoFastEndpointsConfig.ApplyKotoDefaults(EndpointDefinition)`.
    Не breaking. Ограничение: `Config.Endpoints.Configurator` в FastEndpoints 5.35 только на запись, поэтому хост, который
    присваивает свой конфигуратор, должен вызвать `ApplyKotoDefaults` внутри него. Найдено в проекте Repro.

  **Отложено:** Roslyn-анализаторы («`Result` нельзя отбросить», проброс `FirstError`); JSON-конвертер для
  `StronglyTypedId` (сейчас типизированный id как результат команды сериализуется объектом — на границе
  используется `Guid`); синхронная форма хендлера (хендлер без `await` вынужден писать `Task.FromResult<AppResult<T>>(…)`);
  фиксация публичного API; замечания из `ai-ai-ai/docs/koto-feedback.md`.

- **v0.5.0-preview.1** — **новая модель ошибок и конверт ответа** ([ADR-026](adr/ADR-026-error-model-and-envelope.md),
  спека [docs/packages/16](docs/packages/16-error-model-envelope.md)). Цель: отказ едет как значение от агрегата
  до клиента по одному рельсу, все ошибки доходят, у каждой есть типизированные `details`, формат ответа один на
  HTTP/SignalR/Kafka. Пошаговое руководство для потребителей (англ., код до/после):
  [docs/migrations/0.4-to-0.5.md](docs/migrations/0.4-to-0.5.md). **Breaking changes / migration notes:**
  1. **`Error` абстрактный.** Каждый `new Error("code", "msg")` → record в каталоге:
     `public sealed record OtpExpired(DateTimeOffset At) : Error("identity.otp.expired", "…");` — свойства record
     это гарантированные данные (`details`). Коды — не меньше трёх kebab-case сегментов, валидируются при создании;
     тест `ErrorCatalog.ShouldBeValid(asm)` (Koto.Testing) проверяет формат и уникальность.
  2. **`Errors.General.X(...)` → `new Errors.General.X(...)`**; коды стали трёхсегментными:
     `general.value.invalid-length`, `general.entity.not-found`, `general.collection.too-small`, `general.collection.too-large`.
  3. **`Result<T>.Error` → `FirstError`**; проброс `return x.Error;` → `return x.Errors;` (`ErrorList<Error>`
     неявно конвертируется в `Result<T>`). `TapError` удалён (`TapErrors`), `Match`/`MatchAsync` получают весь список,
     `IResultFactory` удалён.
  4. **Хендлеры и диспетчер возвращают `AppResult<T>`** (`Task<AppResult<TResult>>`). `Error.Field` переехал в
     `EnrichedError` (Koto.Application). Из хендлера доменный `Result<T>` выходит одним из трёх глаголов:
     `return x.Errors.ForField(nameof(cmd.Email));` / `return x.Errors.Enrich();` /
     `return x.Errors.Enrich(e => e is MeetupFull f ? new MeetupFullWithAlternative(f, alt.Id) : e.Enrich());`.
     Успех — как раньше: `return dto;`. Ошибки Application-слоя — тоже record'ы (`EmailTaken(Email, ExistingUserId)`).
  5. **`AddKotoApplication` падает при старте**, если у команды/запроса из сканируемых сборок нет хендлера или их
     несколько (`o.ValidateHandlers = false` — отключить).
  6. **Валидация:** `AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), asm)`
     + `AddKotoValidation(asm)` — порядок Logging → Validation → Transaction теперь выразим. Валидаторы выполняются
     последовательно. `MustBeEntity`, `NotEmptyWithKotoError`, `LengthWithKotoError` удалены; обычные FV-правила
     дают `validation.rule.failed` с `details.rule`.
  7. **HTTP: ProblemDetails → `Envelope<T>`:** `{ success, result, errors: [{ code, message, field, details }],
     correlationId, timestamp }`. Успех тоже в конверте (200), void-команды — 200 с `result: null` (было 204),
     `field` в camelCase. `KotoHttpErrorOptions` → `KotoApiOptions` (`MapSuffix`/`MapPrefix` удалены, остались
     `Map(code, status)` и `Map(rule)`; при нескольких ошибках статус задаёт первая). `KotoProblemDetails` удалён.
     `ToHttpResult`/`ToActionResult` принимают только `AppResult<T>`. `EnrichmentGuard` (Development: исключение)
     ловит забытый более полный тип ошибки.
  8. **FastEndpoints:** `app.UseFastEndpoints()` → `app.UseKotoFastEndpoints()` (ошибки биндинга тоже в конверте);
     базовые эндпоинты объявляют `Envelope<TResult>` как response type; `SendCommandAsync`/`SendQueryAsync` удалены.
     `UseKotoApi()` сам настраивает exception handler (без `AddProblemDetails`).
  9. **Клиенты** (landing `api.ts`, `WalletClient`, мобилка RBG): читать `errors[].code / message / field / details`;
     `errorCode`, `errorCodes`, `detail`, `title`, `status` в теле больше нет.
  10. **`Koto.Infrastructure.Http`:** `ServiceHttpClient.ReadResultAsync` разворачивает конверт соседнего сервиса в
      `Result<T>` с `RemoteError`; fallback-коды `general.resource.not-found`, `general.resource.conflict`,
      `general.request.invalid`, `general.server.unexpected`, `general.server.http-error`.
  11. **`Koto.Infrastructure.EFCore`:** `EfCoreUnitOfWork.CommitAsync` бросает, если агрегаты подняли события,
      а outbox не зарегистрирован (раньше терял молча). `ISpecification`/`Specification`/`SpecificationEvaluator`
      удалены. `AddKotoEFCore` регистрирует `KotoDbContext` → `IRepository<,>` из DI наконец резолвится.
  12. **`Koto.Testing`:** `Should()` для `AppResult<T>` (+ `HaveErrorForField`, регистронезависимый — совпадает и `nameof`, и имя
      на проводе), `ErrorCatalog.Scan/ShouldBeValid` (типизированные обогащения `: EnrichedError(Cause)` делят код причины
      и дубликатом не считаются).
  13. Удалены: `IDomainService`, `IResultFactory`, `TapError`, `Specification*`, `MustBeEntity`,
      `NotEmptyWithKotoError`, `LengthWithKotoError`, `KotoProblemDetails`, `KotoHttpErrorOptions`.
  14. `AppResult<T>` намеренно без `Bind`/`Tap`/`Ensure`/`TapErrors` — цепочки строятся на доменном `Result<T>`,
      `AppResult` — финальный результат хендлера (`Map`, `Match`, `MatchAsync`).
  15. `Koto.Api.FastEndpoints` теперь ссылается на `Koto.Validation` (FluentValidation `[12,13)` поверх ссылки
      FastEndpoints 5.35 на FluentValidation 11) — у FE-only потребителей появляется транзитивная FV 12; в RBG эта
      комбинация уже работала с 0.4.
  16. `Koto.EventSourcing.Marten`: Marten **8.37 → 9.58** (мажор; critical advisory GHSA-rfx3-98h7-v3xp закрыт
      только в 9.13+). Код пакета не менялся, тесты с контейнером зелёные, но потребителям Marten стоит проверить
      свои проекции на Marten 9.
  Сборка: Testcontainers 4.16, явный SourceLink убран (даёт SDK); NU1903/NU1904 валят сборку, NU1901/NU1902 —
  предупреждения.

- **v0.4.0** — **первый стабильный релиз** (сведение обкатки на Real Board Games, RBG фазы 0–8):
  все 14 пакетов выходят без суффикса preview; API заморожен по состоянию preview.15, breaking
  изменений нет. EF Core выровнен до 10.0.10. Установка теперь без `--prerelease`.
  Полный список закрытых за проект пробелов: durable ProcessedMessageStore (p5), фикс потери
  доменных событий вне Wolverine-хендлеров / `EfCoreUnitOfWork` (p6), пагинация `PagedList<T>` (p7),
  perfection pass — `INonTransactionalCommand`, sealed `HandleAsync`, DX-фиксы (p8), s2s-auth для
  HTTP ACL (p9), Marten async daemon opt-in (p10), фикс `AddServiceHttpClient` (p11), обязательная
  consumer group (p12), schema-прозрачная шина (p13), дефолтная retry-политика консюмеров (p14),
  `Koto.Testing.Integration` + `IntegrationEventTopics` (p15).

- **v0.3.0-preview.15** — новый пакет **`Koto.Testing.Integration`** (правило трёх из тестов RBG):
  `HeaderTestAuthHandler` (+`AddHeaderTestAuthentication`/`WithTestUser`), `Eventually.AssertAsync`,
  `RawJsonKafkaProducer`. Резолв топика вынесен в `Koto.Application.IntegrationEventTopics` —
  одна конвенция для публикации, подписки и тестов.

- **v0.3.0-preview.14** — **дефолтная retry-политика консюмеров в `UseKotoKafka`**: без неё Wolverine
  уводил сообщение в dead letter после первого исключения — паттерн «throw для ретрая при гонке
  топиков» молча терял события. Теперь: inline-повторы 200мс/1с/3с → отложенные 10с/30с/60с
  (durable при inbox) → dead letter; специфичные политики сервиса имеют приоритет.

- **v0.3.0-preview.13** — **schema-прозрачная шина**: `PublishIntegrationEvents` публикует чистый JSON
  (web-casing, без Wolverine-заголовков) — топики читаются любым инструментом/стеком; новый
  `ListenToIntegrationEvent<T>()` — подписка по конвенции (`T.Topic` + `ReceiveRawJson<T>` + inline).
  Без этого сообщения не-Wolverine продюсеров (интеграционные тесты, другие стеки) молча
  не маппились в типы.
- **v0.3.0-preview.12** — **breaking:** `UseKotoKafka` требует явную consumer group
  (`UseKotoKafka(bootstrap, consumerGroup, assemblies)`): без неё два сервиса могли оказаться
  в одной Kafka-группе с разными подписками — партиции не назначаются, события молча теряются
  (найдено двухсервисным сага-тестом RBG). Также ставится `AutoOffsetReset.Earliest`.
- **v0.3.0-preview.11** — **фикс: `AddServiceHttpClient` был сломан из коробки** — регистрировал
  `CorrelationIdHandler`, зависящий от `ICorrelationIdAccessor`, реализацию которого никто не
  регистрировал (контейнер падал на валидации). Добавлен `NullCorrelationIdAccessor` (TryAdd);
  приложение может подменить своим мостом к API-слою.
- **v0.3.0-preview.10** — `AddKotoMarten(..., asyncDaemon: DaemonMode.Solo)` — опциональный запуск
  Marten async-демона (нужен async-проекциям вроде statement-историй); раньше требовался прямой
  доступ к `AddMarten()`-expression, который Koto скрывает.
- **v0.3.0-preview.9** — s2s-аутентификация для HTTP ACL (закрывает последний запланированный
  пробел RBG фазы 3): клиент — `AddServiceHttpClient(..., o => o.ApiKey = key)` добавляет
  `X-Service-Key` к каждому запросу (`Koto.Infrastructure.Http`); сервер — схема `ServiceKey`
  (`AddAuthentication().AddServiceKey(key)`, `Koto.Api.AspNetCore`), constant-time сравнение,
  principal с ролью `Service` → `Roles("Service")` на внутренних эндпоинтах.
- **v0.3.0-preview.8** — «perfection pass» по итогам RBG фаз 0–2, четыре DX-улучшения + один enabler:
  1. **Авто-конвертация StronglyTypedId** (ADR-023): `KotoDbContext` сам регистрирует pre-convention
     конвертеры для всех id-типов из сборок сущностей — ручные `Properties<XId>().HaveConversion<…>()`
     в контекстах потребителей больше не нужны (включая не-ключевые ссылки и ключи owned-типов).
  2. **`INonTransactionalCommand`** (маркер в Koto.Application): команды с security-счётчиками
     (OTP-попытки) исключаются из `TransactionBehavior` и управляют коммитами явно.
  3. **Конвенционный bootstrap Wolverine** (ADR-024): `UseKotoKafka(bootstrap, assemblies)` +
     `PublishIntegrationEvents(contractAssemblies)` (роутинг по `public const string Topic`,
     fail-fast при отсутствии) в базовом пакете; `UseKotoDurableOutbox(pg)` в
     Koto.Messaging.Wolverine.Postgres (тянет WolverineFx.Postgresql/EntityFrameworkCore).
  4. **`CommandEndpoint`/`QueryEndpoint` реализуют `HandleAsync` sealed** — сабклассы содержат только
     `Configure()`. **Breaking:** свои переопределения `HandleAsync` в наследниках удалить
     (Mapped-варианты уже работали так).
  5. **Marten multi-stream UoW** (ADR-025): `IEventSourcedRepository.Append` + `MartenUnitOfWork`
     (TryAddScoped IUnitOfWork в `AddKotoMarten`) — атомарный коммит нескольких стримов и документов
     одной транзакцией; enabler ledger-сценариев (Wallet RBG). **Breaking:**
     `MartenEventSourcedRepository` получил второй ctor-параметр `MartenAggregateTracker`.
- **v0.3.0-preview.7** — пагинация: `PagedList<T>` в `Koto.Application` (Items/Page/PageSize/TotalCount,
  TotalPages/HasNext/HasPrevious, `Map`, `Empty`) + `IQueryable<T>.ToPagedListAsync(page, pageSize)`
  в `Koto.Infrastructure.EFCore` (COUNT + Skip/Take; требует упорядоченного запроса).
  Возвращайте из query-хендлеров: `IQuery<PagedList<OrderDto>>`.
- **v0.3.0-preview.6** — **фикс потери доменных событий вне Wolverine-хендлеров** (ADR-022):
  `PublishDomainEventsFromEntityFrameworkCore` — codegen-политика, работающая только внутри хендлеров;
  события из обычных HTTP-флоу молча терялись. Новый `EfCoreUnitOfWork<TContext>` в
  `Koto.Infrastructure.EFCore` — дефолтная реализация `IUnitOfWork` (регистрируется в
  `AddKotoEFCore` через TryAddScoped): `CommitAsync` публикует uncommitted domain events через
  `IDbContextOutbox` в одной транзакции с изменениями. E2E-тест `DomainEventOutboxFlowTests`.
  **Docs-фиксы:** README EFCore — durable outbox требует `PersistMessagesWithPostgresql` +
  `UseDurableOutboxOnAllSendingEndpoints` + `Discovery.IncludeAssembly` (раньше опускалось);
  README Wolverine — `AutoProvisionTopics()` → `AutoProvision()`, идемпотентность → ссылка на
  `AddPostgresProcessedMessageStore`.
- **v0.3.0-preview.5** — новый пакет **`Koto.Messaging.Wolverine.Postgres`** (ADR-021): durable
  PostgreSQL-реализация `IProcessedMessageStore` (`AddPostgresProcessedMessageStore(connString, opts)`) —
  дедупликация консюмеров переживает рестарт; авто-создание схемы (`koto.processed_messages`, opt-out),
  фоновая очистка записей старше `IdempotencyWindow`, валидация идентификаторов схемы/таблицы,
  `DeleteExpiredAsync` в публичном API. **Не-breaking изменение базового пакета:** регистрация
  `InMemoryProcessedMessageStore` в `AddKotoWolverine` теперь `TryAddSingleton` (было `AddSingleton`) —
  durable-стор выигрывает независимо от порядка вызовов. Спека: docs/packages/15-wolverine-postgres.md.
- **v0.3.0-preview.4** — docs-only релиз, API не менялся: корневой README (таблица 12 пакетов
  со ссылками на nuget, реальный ручной scaffold вместо несуществующего `Koto.Templates`,
  секция Documentation), фикс примера в `Koto.EventSourcing.Marten/README.md`
  (`Handle` → `HandleAsync`, `ICommandHandler<TCommand, TResult>` без `Result<>` в type arg),
  актуализация CLAUDE.md (12 пакетов на nuget, референс-потребитель agent-server).
- **v0.3.0-preview.1** — критический фикс пайплайна + multi-error Result + FluentValidation 12 +
  новый пакет `Koto.Api.AspNetCore`. **Breaking changes / migration notes для потребителей (IceFlow, Task137):**
  - **Behaviors резолвятся по конкретному типу команды/запроса** (`IPipelineBehavior<CreateUserCommand, Result<T>>`),
    а не по маркеру. Валидаторы `AbstractValidator<КонкретнаяКоманда>` теперь находятся пайплайном
    (раньше — молча игнорировались). Behaviors, реализованные против маркеров
    (`IPipelineBehavior<ICommand<T>, …>`), больше не вызываются — перевести на open generic
    регистрацию или конкретный тип.
  - **Дефолтные behaviors — opt-in:** `AddKotoApplication(o => o.AddLoggingBehavior().AddTransactionBehavior(), asm)`.
    Порядок регистрации = порядок исполнения (рекомендуется Logging → Validation → Transaction).
  - **`Result<T>` multi-error:** `Errors` (все ошибки), `Failure(IEnumerable<Error>)`, null-guards
    в `Success`/`Failure`; статический компаньон `Result.Success()`/`Result.Failure()`/`Result.Combine(...)`;
    `MatchAsync`/`TapErrors`; `IResultBase.Errors`; `IResultFactory<TSelf>` (static abstract `FromErrors`).
  - **`Error`:** добавлен `Field` (имя поля для validation problem details); **удалён `Serialize()`**
    (транспортный хак FV7 — заменён `ValidationFailure.CustomState`).
  - **События:** `IDomainEvent`/`IIntegrationEvent` — `OccurredAt` теперь `DateTimeOffset`,
    `EventId`/`OccurredAt`/`CorrelationId` стали `init` → переживают JSON round-trip
    (дедупликация у консюмеров работает).
  - **`IRepository` переехал:** `Koto.Domain` → `Koto.Application` (поменять `using`; см. ревизию ADR-005).
  - **FluentValidation 7.\* → `[12.0.0,13.0.0)`:** cast-хаки убраны; `MustBeValueObject<T,TSource,TVO>`
    generic по типу источника (не только `string`); доменный `Error` едет через `CustomState` + `ErrorCode`;
    `ValidationBehavior` использует `ValidateAsync` (async-правила работают) и возвращает
    N структурных ошибок вместо склеенной строки.
  - **`Koto.Api.FastEndpoints`:** `KotoProblemDetails` переехал в новый пакет (namespace
    `Koto.Api.AspNetCore`); `StatusCodeFrom` заменён на расширяемый `KotoHttpErrorOptions`;
    **незамапленные коды теперь 422 (было 500)**; `AddKotoApi(configureErrors)`; эндпоинты
    отдают все ошибки `Result.Errors`.
  - **Новый пакет `Koto.Api.AspNetCore`** (ADR-020): `ToHttpResult` (Minimal API) /
    `ToActionResult` (MVC), RFC 7807 multi-error problem details, registry код → статус.
  - **Прочее:** `ConfigureAwait(false)` во всех библиотеках + CA2007 = error (src);
    `Entity.IsTransient` (transient-сущности не равны); `StronglyTypedId.CompareTo` бросает
    при сравнении разных типов id; `IQueryBase`; guard от `ReflectionTypeLoadException`
    при сканировании сборок; `Koto.Testing`: ассерт `HaveErrors(params string[])`.
- **v0.2.0-preview.1** — `Koto.Api.FastEndpoints`: `MappedCommandEndpoint`/`MappedQueryEndpoint`
  (request DTO ≠ command, server-derived поля вне контракта) + `ClaimsPrincipal.GetUserId()`.
  `Koto.Application`: `TransactionBehavior` теперь делает rollback при `Result.Failure`
  (маркер `Koto.Domain.IResultBase`). `AggregateRoot.DomainEvents` помечен `[NotMapped]`.
- **v0.1.0-preview.x** — Phase 1–4 (см. ниже).

## Фазы

### Phase 1 — Domain Core
**Status: DONE** | Опубликовано: v0.1.0-preview.3+
| Пакет | План | Статус |
|---|---|---|
| `Koto.Domain` | [docs/packages/01-domain.md](docs/packages/01-domain.md) | DONE |
| `Koto.Application` | [docs/packages/02-application.md](docs/packages/02-application.md) | DONE |
| `Koto.Validation` | [docs/packages/03-validation.md](docs/packages/03-validation.md) | DONE |

### Phase 2 — Infrastructure
**Status: DONE** | Опубликовано: v0.1.0-preview.3+
| Пакет | План | Статус |
|---|---|---|
| `Koto.Infrastructure.EFCore` | [docs/packages/04-efcore.md](docs/packages/04-efcore.md) | DONE |
| `Koto.Infrastructure.Http` | [docs/packages/05-http.md](docs/packages/05-http.md) | DONE |
| `Koto.EventSourcing.Marten` | [docs/packages/06-marten.md](docs/packages/06-marten.md) | DONE |

### Phase 3 — Messaging + API
**Status: DONE** | Опубликовано: v0.1.0-preview.4+
| Пакет | План | Статус |
|---|---|---|
| `Koto.Messaging.Wolverine` | [docs/packages/07-wolverine.md](docs/packages/07-wolverine.md) | DONE |
| `Koto.Api.FastEndpoints` | [docs/packages/08-fastendpoints.md](docs/packages/08-fastendpoints.md) | DONE |
| `Koto.Api.AspNetCore` | [docs/packages/14-api-aspnetcore.md](docs/packages/14-api-aspnetcore.md) | DONE (v0.3.0-preview.1) |

### Phase 4 — Observability + Testing
**Status: DONE** | Опубликовано: v0.1.0-preview.5
| Пакет | План | Статус |
|---|---|---|
| `Koto.Observability` | [docs/packages/09-observability.md](docs/packages/09-observability.md) | DONE |
| `Koto.Testing` | [docs/packages/10-testing.md](docs/packages/10-testing.md) | DONE |
| `Koto.Scheduling` | [docs/packages/11-scheduling.md](docs/packages/11-scheduling.md) | DONE |
| `Koto.Testing.Architecture` | [docs/packages/12-testing-architecture.md](docs/packages/12-testing-architecture.md) | Отдельный пакет не выпускается: проверки слоёв — `Koto.Testing.Architecture.Layers` в `Koto.Testing` (v0.5.0-preview.2, ревизия ADR-015) |

### Phase 5 — Templates
**Status: NOT STARTED**
| Артефакт | Описание | Статус |
|---|---|---|
| `Koto.Templates` NuGet | dotnet new шаблоны | NOT STARTED |
| `koto-microservice` | полный микросервис (FastEndpoints + EFCore + Wolverine + OTel) | NOT STARTED |
| `koto-domain` | только доменный проект | NOT STARTED |
| `koto-consumer` | Kafka consumer сервис | NOT STARTED |

Подробнее: [docs/packages/13-templates.md](docs/packages/13-templates.md)

### Phase 6 — Samples
**Status: NOT STARTED** | Приоритет: низкий — делать по мере необходимости
| Sample | Паттерны | Статус |
|---|---|---|
| `OrderFlow` | Saga Orchestration + Choreography + Outbox | NOT STARTED |
| `StreamProcessor` | Kafka stream processing, stateful consumers | NOT STARTED |
| `ApiGateway` | YARP + JWT auth + API Composition | NOT STARTED |
| `DataPipeline` | Batch processing + Koto.Scheduling + K8s CronJob | NOT STARTED |
| `RealTimeBoard` | Event Sourcing + CQRS + SignalR + GraphQL | NOT STARTED |

Подробнее: [docs/samples/](docs/samples/)

### Phase 7 — Infrastructure + Guides
**Status: NOT STARTED** | Приоритет: низкий
| Артефакт | Описание | Статус |
|---|---|---|
| `infra/k8s/` | HPA, Ingress, Helm chart шаблон | NOT STARTED |
| `infra/observability/` | Prometheus + Grafana + Loki + Tempo | NOT STARTED |
| `docs/guides/monolith-decomposition.md` | Strangler Fig + Koto при переходе | NOT STARTED |
| `docs/guides/team-topologies.md` | bounded contexts → команды | NOT STARTED |
| `docs/guides/k8s-scaling.md` | HPA + KEDA + Kafka consumer lag | NOT STARTED |
| `docs/guides/fitness-functions.md` | architectural tests — только после Koto.Testing.Architecture | BLOCKED |

---

## ADR — статус

Долг по ADR закрыт (2026-06-29). Итог проверки исходного списка против кода:

- [x] Унифицировать сигнатуру `Result<T>` (один параметр, не `Result<T, Error>`) в ADR-001/002/004/005/009/010 + CLAUDE.md. Оставлены `Result<T, E>` только там, где описывается отвергнутая альтернатива (CSharpFunctionalExtensions).
- [x] Лицензия FluentValidation: ADR-009 был **верен** (Apache 2.0 на всех версиях). Ошибка была в CLAUDE.md и memory (путаница с FluentAssertions) — исправлено.
- [x] Написаны недостающие ADR: **ADR-017** (Koto.Observability), **ADR-018** (Koto.Testing), **ADR-019** (Koto.Infrastructure.Http).
- [x] ~~`UseSqlServer` → `UseNpgsql`~~ — уже было корректно (`UseSqlServer` нигде нет).
- [x] ~~Убрать `Koto.Contracts` из ADR-010~~ — упоминаний `Koto.Contracts` нет; уже `Koto.Application`.
- [x] ~~`IIntegrationEvent` vs `IntegrationEvent`~~ — уже согласовано (интерфейс + abstract record), соответствует коду.
- ℹ️ ADR для Wolverine/FastEndpoints/Scheduling уже существуют (006/008/014) — в исходном списке были перечислены ошибочно.

**Опциональный остаток (не входил в этот проход):** мелкий дрейф API в ADR-014 (`KotoJob` → `ScheduledJobBase`/`BatchJobBase`, `UsePersistentStore` → `UseJobStore`) и ADR-008 (не упоминает `MappedCommandEndpoint`/`MappedQueryEndpoint` из v0.2). Освежить при следующем касании этих пакетов.

**Обновление 2026-07-04 (v0.3.0-preview.1):** ADR-002/003/005/009 получили ревизии (multi-error Result + `IResultFactory`; `Error.Field` − `Serialize()`; перенос `IRepository` в Application; апгрейд FluentValidation до v12). Добавлен **ADR-020** (Koto.Api.AspNetCore — транспорт-независимый Result→HTTP маппинг, fallback 422).
