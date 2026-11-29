# ADR-009: FluentValidation v7 зафиксирован + паттерн MustBeValueObject

**Статус:** ✅ Принято  
**Дата:** 2026-05-10  

---

## 1. Контекст

В проектах Koto применяется подход **«Always Valid Domain Model»**: вся логика валидации инкапсулирована в фабричных методах доменных объектов (`Email.Create`, `OrderId.Create` и т. д.). Метод фабрики возвращает `Result<T>` — либо корректно созданный объект-значение, либо структурированную ошибку.

Параллельно на уровне API использовалась библиотека **FluentValidation** для валидации входящих DTO. Это порождало дублирование: правила валидации прописывались дважды — в доменном фабричном методе и в валидаторе FluentValidation.

Важно уточнить лицензионный факт: **FluentValidation v8+ также распространяется под Apache 2.0**. В рамках Koto версия v7.x остаётся зафиксированной по соображениям стабильности API и предсказуемости обновлений.

Данный ADR фиксирует двухчастное решение: **зафиксировать FluentValidation на версии v7.x** и **внедрить паттерн `MustBeValueObject`** в пакете `Koto.Validation` как мост между валидатором API и доменной логикой.

---

## 2. Требования

### Функциональные

| Категория | Требование |
|---|---|
| Единая точка истины | Логика валидации должна быть описана ровно один раз — в доменном фабричном методе |
| Интеграция с FluentValidation | Паттерн `MustBeValueObject` должен вызывать фабричный метод и преобразовывать `Error` в сообщение об ошибке FluentValidation |
| Поддержка объектов-значений | Метод `MustBeValueObject` должен работать с любым фабричным методом сигнатуры `Func<string, Result<T>>` |
| Поддержка сущностей | Метод `MustBeEntity` должен поддерживать фабрики с несколькими полями для построения сущностей |
| Коллекции | Метод `ListMustContainNumberOfItems(min, max)` должен проверять количество элементов с использованием `Errors.General` для консистентных сообщений |
| Перегрузки с `Errors.General` | Перегрузки `NotEmpty()` и `Length()` должны сериализовывать ошибки через `Errors.General` для единообразного формата |

### Нефункциональные

| Категория | Требование | Критичность |
|---|---|---|
| Лицензионная чистота | Используемая версия FluentValidation должна быть под Apache 2.0 | Обязательно |
| Устранение дублирования | При изменении доменной валидации API-валидация должна обновляться автоматически | Обязательно |
| Обратная совместимость | Существующие валидаторы не должны требовать немедленного рефакторинга | Высокая |
| Минимализм зависимостей | `Koto.Validation` должен зависеть только от `Koto.Domain` и `FluentValidation` v7.x | Высокая |
| Читаемость | Синтаксис `MustBeValueObject` должен быть таким же лаконичным, как встроенные методы FluentValidation | Средняя |

---

## 3. Решение

### Описание

**Зафиксировать FluentValidation на версии 7.x (Apache 2.0) и реализовать в `Koto.Validation` паттерн `MustBeValueObject`, делегирующий валидацию доменным фабричным методам.**

#### Фиксация версии

В файле проекта `Koto.Validation.csproj` версия FluentValidation явно ограничена диапазоном `[7.*, 8.0)`:

```xml
<PackageReference Include="FluentValidation" Version="[7.*,8.0)" />
```

Это исключает случайное обновление до v8+ — ни через `dotnet update`, ни через Dependabot.

#### Паттерн MustBeValueObject

Вместо дублирования правил в валидаторе FluentValidation напрямую вызывается доменный фабричный метод:

```csharp
// Раньше: логика валидации дублировалась
RuleFor(x => x.Email)
    .NotEmpty()
    .MaximumLength(150)
    .EmailAddress();  // эти правила уже есть в Email.Create — ДУБЛИРОВАНИЕ

// Теперь: один вызов фабрики — единая точка истины
RuleFor(x => x.Email)
    .MustBeValueObject(Email.Create);  // вызывает доменную фабрику, Error → сообщение об ошибке
```

#### Реализация в Koto.Validation

```csharp
// Основной метод: строка → объект-значение через фабрику
public static IRuleBuilderOptions<T, string> MustBeValueObject<T, TValueObject>(
    this IRuleBuilder<T, string> ruleBuilder,
    Func<string, Result<TValueObject>> factory)
    where TValueObject : class
{
    return (IRuleBuilderOptions<T, string>)ruleBuilder.Custom((value, context) =>
    {
        var result = factory(value);
        if (result.IsFailure)
            context.AddFailure(result.Error.Serialize());
    });
}

// Для сущностей с несколькими полями
public static IRuleBuilderOptions<T, TElement> MustBeEntity<T, TElement, TEntity>(
    this IRuleBuilder<T, TElement> ruleBuilder,
    Func<TElement, Result<TEntity>> factory)
    where TEntity : class
{
    return (IRuleBuilderOptions<T, TElement>)ruleBuilder.Custom((value, context) =>
    {
        var result = factory(value);
        if (result.IsFailure)
            context.AddFailure(result.Error.Serialize());
    });
}

// Для коллекций: проверка количества элементов с Errors.General
public static IRuleBuilderOptions<T, IList<TElement>> ListMustContainNumberOfItems<T, TElement>(
    this IRuleBuilder<T, IList<TElement>> ruleBuilder,
    int? min = null, int? max = null)
{
    return (IRuleBuilderOptions<T, IList<TElement>>)ruleBuilder.Custom((list, context) =>
    {
        if (min.HasValue && list.Count < min.Value)
            context.AddFailure(Errors.General.InvalidLength(min.Value, list.Count).Serialize());
        if (max.HasValue && list.Count > max.Value)
            context.AddFailure(Errors.General.InvalidLength(max.Value, list.Count).Serialize());
    });
}

// Перегрузки с Errors.General для консистентного сериализованного формата ошибок
public static IRuleBuilderOptions<T, string> NotEmpty<T>(
    this IRuleBuilder<T, string> ruleBuilder)
{
    return (IRuleBuilderOptions<T, string>)ruleBuilder.Custom((value, context) =>
    {
        if (string.IsNullOrWhiteSpace(value))
            context.AddFailure(Errors.General.ValueIsRequired().Serialize());
    });
}

public static IRuleBuilderOptions<T, string> Length<T>(
    this IRuleBuilder<T, string> ruleBuilder, int min, int max)
{
    return (IRuleBuilderOptions<T, string>)ruleBuilder.Custom((value, context) =>
    {
        if (value is not null && (value.Length < min || value.Length > max))
            context.AddFailure(Errors.General.InvalidLength(min, max).Serialize());
    });
}
```

#### Принцип единой точки истины

При изменении доменного правила — например, ограничения длины `Email` — обновляется только `Email.Create`. Валидатор FluentValidation получает это изменение автоматически, так как сам ничего не знает о конкретных правилах:

```
До:  API валидатор → дублирует правила  ┐
     Доменная фабрика → содержит правила ┘  (две точки истины)

После: API валидатор → вызывает фабрику → фабрика содержит правила  (одна точка истины)
```

### Аргументация

| Критерий | Обоснование |
|---|---|
| Лицензионная безопасность | FluentValidation v7.x и v8+ распространяются под Apache 2.0; фиксация на v7 в Koto нужна для стабильности API и контролируемого апгрейда |
| Устранение дублирования | `MustBeValueObject` делегирует валидацию фабричному методу, который уже является единственным авторитетным источником правил для данного объекта-значения |
| Автоматическая согласованность | Любое изменение доменной валидации немедленно отражается на уровне API без ручного обновления валидаторов |
| Стабильность и знакомость | FluentValidation v7 — зрелая, хорошо документированная библиотека, которую команда знает в деталях. Миграция на альтернативу не даёт сопоставимого выигрыша |
| Минимальные изменения | Существующие валидаторы продолжают работать. `MustBeValueObject` — аддитивное расширение, а не замена всего API |
| Консистентность ошибок | Перегрузки `NotEmpty()` и `Length()` используют `Errors.General`, что обеспечивает одинаковый формат сериализованных ошибок по всей системе |

#### Последствия

**Положительные:**
- Логика валидации живёт ровно в одном месте — в доменном фабричном методе
- API-валидация автоматически отражает доменные инварианты без ручной синхронизации
- FluentValidation в используемом диапазоне версий остаётся под Apache 2.0 — никаких лицензионных рисков
- Команда сохраняет знакомый синтаксис и экосистему FluentValidation
- Ошибки сериализуются через `Errors.General` — единый формат по всей системе

**Негативные:**
- `Koto.Validation` вводит внешнюю зависимость от FluentValidation v7 (принято осознанно — только на уровне инфраструктуры API, не в `Koto.Domain`)
- Если FluentValidation v7 обнаружит критическую уязвимость без патча в v7-ветке — потребуется миграция на альтернативу
- Разработчики, привыкшие к `v8+` или Validot, должны адаптироваться к API v7

**Зависимости:**
- `Koto.Validation` зависит от `Koto.Domain` (для типов `Result<T>` и `Errors.General`)
- Все API-проекты, использующие FluentValidation, должны ссылаться на `Koto.Validation`, а не напрямую на FluentValidation
- Будущие решения об изменении механизма валидации на API-границе требуют нового ADR

---

### 4. Альтернативы

| Вариант | Плюсы | Минусы | Почему отклонён |
|---|---|---|---|
| **FluentValidation v8+ (Apache 2.0)** | Актуальная версия, новые возможности, долгосрочная поддержка | Требует плановой миграции API и ретестов валидаторов | Отложено: v7 полностью закрывает текущие потребности, а паттерн `MustBeValueObject` уже стабилизирован на v7 |
| **Validot (MIT)** | Отличная производительность (аллокации близки к нулю), лицензия MIT навсегда | Меньшее сообщество, иной API — нужна переподготовка команды, меньше готовых примеров и интеграций | Стоимость миграции и переобучения не оправдана; выигрыш в производительности незначителен на уровне API-валидации |
| **Только Data Annotations** | Встроено в .NET, нет внешних зависимостей | Недостаточно выразителен для сложных доменных правил; невозможно делегировать фабричному методу | Не поддерживает паттерн `MustBeValueObject`; слишком ограничен для реальных сценариев |
| **Кастомный пайплайн без FluentValidation** | Полный контроль, нет внешних зависимостей | Значительный объём кода для реализации; нет готовой интеграции с ASP.NET Core; потеря знакомого DSL | Объём поддерживаемого кода неоправданно вырастет; FluentValidation v7 уже решает эту задачу |
| **Только доменная валидация (без FV)** | Максимально простая архитектура; единая точка истины без дополнительных слоёв | Сложнее пробросить ошибки до API-слоя с правильным маппингом на конкретные поля DTO | Маппинг ошибок домена на HTTP-поля требует собственной инфраструктуры; FluentValidation уже делает это из коробки |

---

### 5. Риски

1. **Критическая уязвимость безопасности в FluentValidation v7 без патча**  
   *Меры:* Мониторить GitHub Advisory Database для `FluentValidation`. При обнаружении незакрытой уязвимости в v7 — немедленно выпустить ADR о миграции на Validot или иную альтернативу. Оценку проводить раз в квартал.

2. **Случайное обновление до v8+ через автоматические инструменты (Dependabot, Renovate)**  
   *Меры:* В `Koto.Validation.csproj` явно задан диапазон `[7.*, 8.0)`. Добавить проверку в CI: если разрешённая версия FluentValidation выходит за этот диапазон — сборка падает с понятным сообщением.

3. **Несогласованное применение паттерна: часть валидаторов дублирует правила, часть использует MustBeValueObject**  
   *Меры:* Зафиксировать правило в CONTRIBUTING.md и шаблоне ревью PR: любой `RuleFor`, где поле соответствует объекту-значению, обязан использовать `MustBeValueObject`. Добавить Roslyn-анализатор или ревью-чеклист.

4. **Доменная фабрика возвращает недостаточно детализированный Error, неудобный для пользователя API**  
   *Меры:* Требование к фабричным методам: `Error.Code` должен однозначно идентифицировать поле и тип нарушения. Стандарт сериализации `Errors.General` закрывает большинство случаев; специфичные ошибки документируются в ADR соответствующего объекта-значения.

5. **Рост числа перегрузок в Koto.Validation без контроля**  
   *Меры:* Новые методы расширения в `Koto.Validation` добавляются только при наличии не менее трёх реальных use-case в кодовой базе. Каждое добавление фиксируется в CHANGELOG пакета. Размытие ответственности пакета требует нового ADR.

---

## Ревизия 2026-07-04 (v0.3.0-preview.1)

**FluentValidation обновлена с `[7.*, 8.0)` на `[12.0.0, 13.0.0)`.** Пиннинг v7 «ради стабильности API» перестал окупаться: он требовал cast-хаков, завязанных на internals v7, лишал потребителей современного FV и блокировал async-правила. Паттерн `MustBeValueObject` — единая точка истины в доменной фабрике — полностью сохранён и усилен.

Что изменилось:

- **Cast-хаки удалены.** В FV8+ `Custom()` возвращает `IRuleBuilderOptionsConditions<T, TProperty>` — честный возвращаемый тип вместо `(IRuleBuilderOptions<T, string>)(object)…`.
- **`MustBeValueObject<T, TSource, TValueObject>` generic по типу источника.** Фабрики из `int`, `Guid`, `decimal` и т. д. теперь поддерживаются наравне со `string` (`RuleFor(x => x.Quantity).MustBeValueObject(Quantity.Create)`); вывод типов работает через method group. `MustBeEntity` делегирует `MustBeValueObject` (то же поведение, отдельное имя для читаемости).
- **Структурные ошибки вместо `Serialize()`-строк.** Доменный `Error` едет в `ValidationFailure.CustomState` (+ `ErrorCode = Error.Code`), а не сериализованной строкой в `ErrorMessage`. `ValidationBehavior` разбирает `CustomState` и возвращает `Result` с настоящими `Error` по полям (`Error.Field = PropertyName`) — N ошибок валидации дают N структурных ошибок, ничего не склеивается в одну строку.
- **`ValidationBehavior` использует `ValidateAsync`** — правила `MustAsync`/`CustomAsync` больше не бросают `AsyncValidatorInvokedSynchronouslyException`. `TResponse` ограничен `IResultFactory<TResponse>` — создание failure типобезопасно, без рефлексии.
- Риск №2 из исходного ADR (случайное обновление до v8+) снят вместе с пиннингом; диапазон `[12.0.0,13.0.0)` защищает от случайного перехода на будущий мажор v13.

Альтернатива «FluentValidation v8+» из §4, ранее отклонённая как «отложено», принята в виде актуальной v12.

## Ревизия 2026-11-29 (v0.5.0-preview.4)

**Фабрика разбирает; обязательность — правило того, кому значение нужно.**

Исходный текст этого ADR и все примеры учили писать фабрику так:
`if (string.IsNullOrWhiteSpace(value)) return new EmailIsRequired();`. Это ошибка в понимании. Фабрика value
object — отображение множества всех строк во множество допустимых значений (либо в причину, по которой строка
значением не является). Пустая строка — просто не почта. А нужна ли почта вообще, от самой почты не зависит:
это правило сущности или запроса, которым она нужна.

Библиотека сама подталкивала к ошибке: `MustBeValueObject` передавал фабрике `null`, и фабрике приходилось
на него отвечать. Изменение:

- `MustBeValueObject` не вызывает фабрику для отсутствующего значения (`null`) и сам добавляет
  `Errors.General.ValueIsRequired` с именем поля.
- Необязательность пишется в валидаторе явно — там, где запрос проверяется, на уровне Application:
  `RuleFor(x => x.Phone).MustBeValueObject(Phone.Create).When(x => x.Phone is not null)`. Читается как правило:
  «если значения нет — хорошо, если есть — оно должно быть допустимым». Nullable-тип сам по себе значение
  необязательным не делает.
- Фабрики принимают ненулевое значение (`Create(string address)`) и не имеют ошибки «обязательно».
- Агрегат выражает обязательность типом: `Customer.Register(Email email)`.
- Ошибка составного объекта называется по владельцу правила: `OrderLineHasNoProduct` («строке нужен товар»),
  а не `ProductIsRequired`.

Отклонено:
- оставить `null` фабрике и требовать `.NotEmpty()` перед `MustBeValueObject` — для пустой строки клиент получал
  бы две ошибки на одно поле, а для `null` фабрика падала бы с исключением;
- выводить необязательность из типа свойства (`string?` — можно не присылать) без `When` — отклонено владельцем
  2026-11-30: проверка оказалась бы спрятана в библиотеке, а в валидаторе обязательное и необязательное поле
  выглядели бы одинаково. Явная запись лучше читается и ничего не скрывает;
- отдельный метод вроде `MustBeValueObjectWhenPresent` — второй способ сказать то же, что говорит `When`.
