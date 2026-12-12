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

В выводе: `Postgres container: attempt 1 failed (Simulated failure of attempt 1 …), next one in 2 s.`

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
