# Раунд 5, поток Ж: устойчивый старт общего контейнера

Ветка `fix/rv5-tests` от `52b1e3b`. `src/` и сами тесты не менялись, число тестов прежнее.

## Сделано
- `tests/Shared/ContainerStart.cs`: старт контейнера с повторами. Четыре попытки, паузы 2, 5 и 15 с (22 с всего), не
  дольше 3 минут на попытку (Kafka под нагрузкой стартовала 66 с). Каждая попытка берёт новый контейнер, неудавшийся
  удаляется. Если не вышло, причина запоминается на всю сборку.
- `tests/Shared/DockerTestFramework.cs`: свой xUnit test framework. Если контейнер не стартовал, один тест с трейтом
  `Integration` падает с причиной, остальные такие тесты пропускаются. Тесты без Docker выполняются как обычно.
  xUnit 2.9.3 не умеет пропускать тест по ходу прогона (`$XunitDynamicSkip$` есть только в `xunit.assert`, runner
  второй версии его не знает), поэтому без своего framework не обойтись.
- `TestPostgres` и `KafkaFixture` стартуют через `ContainerStart`. Kafka была так же хрупка: один `StartAsync`.
- Пять тестовых проектов подключают оба файла и атрибут `Xunit.TestFramework`.
- `scripts/test-all.sh` и `scripts/test-fast.sh` менять не пришлось.

## Критерии приёмки

### 1. Повтор запуска
`KOTO_TESTS_FAIL_CONTAINER_STARTS=1` (первая попытка каждого контейнера падает), все пять сборок зелёные:

| Сборка | Прошло из всех |
|---|---|
| Koto.Infrastructure.EFCore.Tests | 67 / 67 |
| Koto.EventSourcing.Marten.Tests | 51 / 51 |
| Koto.Scheduling.Tests | 17 / 17 |
| Koto.Messaging.Wolverine.Postgres.Tests | 75 / 75 |
| Koto.Messaging.Wolverine.Tests (Kafka) | 51 / 51 |

В выводе обычного `dotnet test`:
`[xUnit.net …] Koto.…Tests: Postgres container: attempt 1 failed (Simulated failure of attempt 1 …), next one in 2 s.`
(диагностическое сообщение xUnit; включено в `tests/Shared/xunit.runner.json`).

Настоящий сбой Ryuk переменной не изобразить, поэтому отдельная проба: в первой попытке образ Ryuk
(`TestcontainersSettings.ResourceReaperImage`) указывал в никуда, во второй настоящий.
`attempt 1: DockerApiException …`, `attempt 2: started`. Testcontainers не кэширует неудачный запуск Ryuk, так что
повтор имеет смысл. Именно отмену по таймауту (`Initialization has been cancelled`) проба не воспроизводит.

### 2. Одно сообщение вместо десятков падений
Недоступный Docker: `DOCKER_CONTEXT=koto-nope`. `DOCKER_HOST` на несуществующий сокет из задания не годится:
Testcontainers молча переходит на `/var/run/docker.sock`, и все 67 тестов проходят.

| Сборка | до | после: прошло / упало / пропущено |
|---|---|---|
| Koto.Infrastructure.EFCore.Tests | 13 / **54** / 0 | 13 / 1 / 53 |
| Koto.EventSourcing.Marten.Tests | — | 0 / 1 / 50 |
| Koto.Scheduling.Tests | — | 15 / 1 / 1 |
| Koto.Messaging.Wolverine.Postgres.Tests | — | 4 / 1 / 70 |
| Koto.Messaging.Wolverine.Tests | — | 44 / 1 / 6 |

Код выхода везде 1. Единственное падение:

```
Koto.Tests.Shared.ContainerStartException : The Postgres container of the tests did not start after 4 attempts.
Check: is Docker running (`docker info`)? Is the machine overloaded (Ryuk and the container miss their timeouts then)?
Then run again: scripts/test-all.sh, or dotnet test tests/<project>. Tests without Docker: scripts/test-fast.sh --all.
Last error: Could not find a part of the path '/Users/ivan/.docker/contexts/meta/d11e…/meta.json'.
This one test reports it for the assembly; its other Docker tests are skipped.
---- System.TypeInitializationException … DockerConfigurationException : The Docker context 'koto-nope' does not exist.
```

Остальные: `Skipped … Not run: the container did not start, see the one failed test of this assembly.`

С фильтром прогон тоже красный: `--filter FullyQualifiedName~OwnRetryPolicyTests` даёт `Failed: 1, Skipped: 5`,
`~KafkaWireTests` — `Failed: 1, Skipped: 4`. Падающего теста-стража отдельным `[Fact]` нет именно поэтому: фильтр его
бы отрезал, и прогон из одних пропусков был бы зелёным.

Быстрый прогон без трейта, как раньше, подсказывает: `Postgres needs Docker, but this run excludes integration tests…`.

### 3. Имитация
Команды и вывод выше: недоступный Docker и падающая первая попытка.

### 4. Не медленнее
Стена, три прогона `dotnet test … --no-build` (`test-fast.sh --all -- --no-build`), с. Машину делили другие сессии
(load average 7–13).

| | до | после |
|---|---|---|
| `scripts/test-fast.sh --all` | 11.8 / 7.1 / 7.1 | 7.3 / 7.3 / 7.1 |
| Koto.Infrastructure.EFCore.Tests (Postgres) | 16.9 / 17.1 / 16.6 | 16.5 / 16.5 / 16.7 |
| Koto.Messaging.Wolverine.Tests (Kafka) | 11.9 / 11.1 / 10.1 | 12.6 / 10.1 / 11.4 |

Без Docker сборка теперь идёт около 22 с вместо долей секунды: это паузы между попытками. Зелёный прогон их не видит.

### 5. Kafka
`KafkaFixture` стартует через тот же `ContainerStart`, строки Kafka есть во всех таблицах выше.

`dotnet build Koto.slnx` — 0 предупреждений; `sync-snippets.py --check` и `check-skill-names.py` зелёные. Полный
`dotnet test Koto.slnx` не запускал.

## Решил сам
- Падает не отдельный тест-страж, а первый дошедший Docker-тест сборки, и он не выполняется. Так прогон красный при
  любом фильтре и тогда, когда этому тесту контейнер на деле не нужен.
- Тест с трейтом `Integration` перед запуском ждёт старт общего Postgres: иначе параллельные классы успевали бы упасть
  каждый по разу. Старт по-прежнему ленивый, тесты без Docker его не ждут.
- Если не стартовал брокер одного Kafka-класса, пропускаются Docker-тесты всей сборки, включая класс, чей брокер мог
  подняться. Прогон всё равно красный, а причина одна.
- Повторяется любая ошибка старта, без списка «временных»: лишние 22 с при неработающем Docker дешевле пропущенного
  временного сбоя.

## Ломающие изменения
Нет: изменения только в тестах репозитория.

## Тексты для README, скилла, руководства миграции
README, скиллу и руководству миграции ничего не нужно.

## Чужие файлы
`CLAUDE.md`, секция «Тесты: быстрый цикл и полный набор», по желанию добавить строку:

```
- Контейнер не стартовал после 4 попыток — в сборке падает один тест с причиной, остальные Docker-тесты пропущены
  (`tests/Shared/DockerTestFramework.cs`); читать это одно падение. Новая тестовая сборка с контейнером подключает
  `ContainerStart.cs`, `DockerTestFramework.cs` и атрибут `Xunit.TestFramework`, как соседние `.csproj`.
```

## Не сделано и почему
- Паузы и число попыток не настраиваются переменными окружения: пока незачем.
- Выносить помощник в `Koto.Testing.Integration` для потребителей не стал: это новый публичный API.

## Дополнение: гонка в Koto.Api.FastEndpoints.Tests

`HttpAnswersTests.A_refusal_is_the_same_envelope_byte_for_byte` падал в полном прогоне с «This JsonSerializerOptions
instance is read-only…» из `MapFastEndpoints`.

### Причина
Две статики FastEndpoints 5.35, по одной на процесс. `src/` ни при чём: в продукте хост один.

1. **Опции сериализатора.** Каждый `MapFastEndpoints` заменяет общий `Config.Serializer.Options` новым экземпляром и
   продолжает его менять. xUnit гоняет тестовые классы параллельно: хост A, стартуя, берёт уже заменённый экземпляр
   хоста B, который успел обслужить запрос и запечатан.
   Проверено временным тестом: A остановлен внутри `configure`, B стартует и отвечает на `/ping`; дальше A видит
   «options are still mine: False; read-only: True», и присваивание `TypeInfoResolver` даёт то же исключение. В цикле
   падали `AddTypedHeaderValueParsers` (4) и `IgnoreToHeaderAttributes` (1) внутри `MapFastEndpoints`.
2. **`ServiceResolver`.** Вылез, когда убрали параллельность: `Factory.Create` (юнит-тесты `MappedEndpointTests`) берёт
   сервисы у последнего смапленного хоста, уже уничтоженного (`ObjectDisposedException`, 171 прогон из 200). Раньше его
   прикрывал порядок: эти тесты обычно успевали до первого `Dispose`.

### Исправление
- `OneHostAtATime.cs`: `[assembly: CollectionBehavior(DisableTestParallelization = true)]`. Атрибут сборки, а не общая
  коллекция: новый класс не может забыть к ней присоединиться.
- `MappedEndpointTests`: на время теста держат свой живой хост. Утверждения не менялись.

Пауз и повторов нет.

### Доказательство
200 прогонов сборки (50 раундов по 4 копии параллельно, load average 30–70):

| | красных из 200 |
|---|---|
| до | **6** |
| только без параллельности | 171 (вторая статика) |
| после | **0** |

104 теста; сборка идёт 1–3 с, как и до правки.

### Остальные тестовые проекты
| Проект | Подвержен сейчас | Почему |
|---|---|---|
| Shop.Tests | нет | FastEndpoints-хост поднимает один класс (`PromoCodeEndpointTests`), внутри класса тесты идут по очереди. Второй такой класс вернёт гонку |
| Shop.Behaviour.Tests | нет | два класса, но FastEndpoints только у `Shop_built_with_Koto` |
| Koto.Testing.Integration.Tests | нет | FastEndpoints не использует |

`Factory.Create` вне моей сборки нигде не вызывается.

### Абзац для README `Koto.Api.FastEndpoints` (в `Koto.Testing.Integration` не нужен)

```markdown
### Several hosts in one test process

FastEndpoints keeps its serializer options and its service resolver in static fields, one per process, and every host
that maps endpoints replaces them. xUnit runs test classes in parallel, so two hosts (`WebApplicationFactory`,
`TestServer`) starting at once can fail with `InvalidOperationException: This JsonSerializerOptions instance is
read-only or has already been used…`, now and then. If more than one test class of an assembly starts a FastEndpoints
host, run the classes one after another:

    [assembly: CollectionBehavior(DisableTestParallelization = true)]

A unit test with FastEndpoints' `Factory.Create` in the same assembly takes services from the last mapped host: after
that host is disposed it throws `ObjectDisposedException`. Keep a host alive for the test, or move such tests to an
assembly that starts no host.
```

### Решил сам
- Параллельность выключена во всей сборке, хотя части классов хост не нужен: сборка идёт секунды, а разметка по
  классам была бы договорённостью.
- В `samples/Shop.Tests` ничего не менял (не мои файлы, гонки сейчас нет).

### Не сделано
- Исходники FastEndpoints 5.35 не читал (установка декомпилятора не разрешена): причина установлена временными тестами
  через публичный API, стеками и документацией.
- Датчика на `Factory.Create` без живого хоста нет: новый такой тест надо писать по образцу `MappedEndpointTests`.

## Ревью
`round5/reviews/tests.md`: принято, четыре мелочи и подозрения.

| Замечание | Ответ |
|---|---|
| М-1: повтор не виден в обычном выводе | исправлено: пишется диагностическим сообщением xUnit (`ContainerStart.Log`), `diagnosticMessages` включён. Первая версия отчёта утверждала, что строка видна, а она была только на `verbosity=detailed` |
| М-2: зависший старт молчит о пределе | исправлено: если истёк предел, в строке повтора и в итоговом сообщении `not started within 3 min, the limit of an attempt`. Проверено временным пределом 50 мс (Scheduling: четыре строки, `Failed: 1, Skipped: 1`) |
| М-3: копии в пяти `.csproj` | `tests/Shared/DockerTests.props`; без импорта проект не компилируется. `scripts/affected-tests.py` теперь идёт по `Import`: иначе правка этих файлов не задевала бы ни один проект в быстром цикле |
| М-4: «after 1 attempts», `tests/<project>` | исправлено, подставляется имя сборки |
| Подозрение 1: статик `_reported` | поле на прогон у исполнителя (`StrongBox<bool>`) |
| Подозрение 2: подключение к Docker выбирается раз на процесс | не менял: повтор лечит Ryuk и сам контейнер, «Docker ответил секундой позже» — нет. Это устройство Testcontainers, прогон в таком случае красный с понятной причиной |
| Подозрение 3: нестабильный быстрый тест на базе | не воспроизводил, лога нет |

После правок: без Docker — 1 падение и пропуски (13/1/53, 0/1/50, 15/1/1, 4/1/70, 44/1/6 прошло/упало/пропущено), с
одной неудачной попыткой — все пять сборок зелёные; `dotnet build Koto.slnx --no-incremental` без предупреждений.
