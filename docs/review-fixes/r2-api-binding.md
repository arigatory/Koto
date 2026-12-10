# Поток api-binding, раунд 2 (ADR-038)

Ветка `fix/rv2-api-binding` от `7f5c45b`. Решения: `adr/ADR-038-binding-and-startup-checks.md`.
Проверка: `dotnet build Koto.slnx` — 0 ошибок, 0 предупреждений; `dotnet test Koto.slnx` — все 17 тестовых проектов
зелёные (включая Testcontainers и `samples/`); `python3 scripts/sync-snippets.py --check` проходит.

## Находки

| Находка | Статус | Чем доказано |
|---|---|---|
| Н1: `string? Note` без `= null` обязателен в теле | Исправлено: модификатор `KotoJson` снимает `IsRequired` с nullable-параметра конструктора без значения по умолчанию (FastEndpoints, Minimal API, MVC) | `StrictBindingTests.A_nullable_parameter_without_a_default_may_be_absent` (Minimal, MVC; `record NoteThing(Guid Id, string? Note, int? Copies)` без `= null`), `StrictBindingEndpointTests.A_nullable_parameter_without_a_default_may_be_absent` |
| Н6: `null` в элементах коллекций | Исправлено: `OnDeserialized`-проверка для коллекций с ненулевым ссылочным элементом (`List<string>`, `string[]`, `IEnumerable<T>`…), путь с индексом на любой глубине; `List<string?>` допускает `null` | `StrictBindingTests.A_null_element_of_a_list_of_non_nullable_values_is_required_with_its_index`, `.Null_elements_are_named_by_their_path_at_any_depth` (`items[1].tags[2]`, `codes[0]`), `StrictBindingEndpointTests.A_null_element_of_a_list_of_non_nullable_values_is_required_with_its_index` |
| Н6: `init`-свойства команд-классов | Исправлено: ненулевое ссылочное свойство вне конструктора, оставшееся `null` (`= default!`), — `is-required`; `required` соблюдает STJ; значимое `init` без `required` необязательно (инициализатор неотличим), это описано в README | `StrictBindingTests.Init_properties_of_a_class_command_follow_the_same_rule`, `StrictBindingEndpointTests.A_non_nullable_init_property_left_out_is_required` |
| Н6: query-параметры FastEndpoints | Исправлено: `RequestDeserializer` выбирает опции по запросу — имена из маршрута и query string этого запроса не обязательны в теле; без них значение по-прежнему обязательно | `StrictBindingEndpointTests.A_value_from_the_query_string_is_not_required_in_the_body` |
| Н6: хост со своим `Configurator` | Исправлено автоматически: `UseKotoFastEndpoints`/`MapKotoFastEndpoints` после `configure` ставят композицию «Koto, затем хост»; маршрутные параметры больше не зависят от конфигуратора (берутся из запроса). `ApplyKotoDefaults` больше не публичный | `StrictBindingEndpointTests.A_host_with_its_own_endpoint_configurator_keeps_the_Koto_defaults` (route+body → 200, route-only без тела → 200, конфигуратор хоста вызван); без композиции тест красный (проверено) |
| Н7: разные коды для сломанного JSON | Исправлено: одна дорога `KotoJson.ErrorsFor(JsonException)` для FastEndpoints, Minimal API и MVC: не тот тип — `general.request.malformed` с полем, не JSON — `general.request.malformed` без поля; текст STJ клиенту не уходит. `validation.binding.failed` больше не возникает | `StrictBindingTests.A_value_of_the_wrong_type_is_a_malformed_request_bound_to_its_field`, `.A_broken_document_is_a_malformed_request_bound_to_no_field` (Minimal, MVC), те же имена в `StrictBindingEndpointTests` |
| Н2: проверка зависимостей конструирует хендлеры | Исправлено: `ServiceGraph` читает конструкторы (выбор как у контейнера) и спускается по `ServiceDescriptor.ImplementationType` через `IServiceProviderIsService`; ничего не создаётся. Транзитивные пропуски по-прежнему находятся, с цепочкой | `KotoStartupChecksTests.A_dependency_that_needs_the_request_is_checked_without_being_built` (фабрика с NRE не вызвана ни проверкой, ни стартом хоста), `.A_handler_is_not_built_by_the_start_up_check` (конструктор читает `state.User!`), `.A_missing_dependency_of_a_dependency_is_refused_at_start`, прежние `A_handler_dependency_that_is_not_registered…`, `A_behavior_that_needs_logging…` |
| Н2/Н13: провал проверки не запоминается | Исправлено: `KotoStartupValidator` хранит текст провала и бросает его без повторного прогона | `KotoStartupChecksTests.A_failed_check_is_remembered_and_not_run_again_on_every_dispatch` (3 dispatch → 1 прогон) |
| Н9: порядок behaviors | Исправлено: ошибка старта, если Logging внутри Transaction (`Koto.Application`), Validation внутри Transaction или Logging внутри Validation (`Koto.Validation`), в том числе через несколько вызовов `AddKotoApplication` | `KotoStartupChecksTests.Logging_inside_the_transaction_is_refused`, `.The_order_is_checked_across_several_AddKotoApplication_calls`; `ValidationStartupChecksTests.Validation_inside_the_transaction_is_refused`, `.Validation_added_by_a_later_AddKotoApplication_call_lands_inside_the_transaction_and_is_refused`, `.Logging_inside_validation_is_refused` |
| Н13: `Must()` → `validation.predicate.failed` | Исправлено документацией: README `Koto.Validation` показывает `.WithErrorCode("ctx.entity.problem")` для каждого предиката; код по умолчанию оставлен (ADR-038 §3.8) | README |
| Ф12: `ICommand`/`ICommandHandler` против FastEndpoints | Механизма в пакете нет, обосновано в ADR-038 §3.9 (проверено компиляцией: глобальный алиас не покрывает обобщённые типы и ломает существующие алиасы, CS1537). Найдено правило языка: `using Koto.Application;` после file-scoped `namespace` побеждает `using FastEndpoints;` файла для всех арностей — добавлено в README `Koto.Api.FastEndpoints` | ADR-038 §3.9; `VerticalSliceTests` (прежний рецепт) |

Не сделано / вынесено:
- GET-запросы (query-объекты) строгой привязкой по-прежнему не покрыты: тело не читается. Без изменений с раунда 1.
- Зависимости, которые создаёт фабрика (`AddScoped(sp => new X(sp.GetRequiredService<Y>()))`), стартовая проверка не видит —
  это цена отказа от конструирования (ADR-038, «Негативные»).

## Ломающие изменения

**A nullable constructor parameter is optional without `= null`.**
```csharp
// before: Note was required in the body unless it had a default
public sealed record AddNoteCommand(Guid Id, string? Note = null) : ICommand;
// after: the type says it; both forms behave the same
public sealed record AddNoteCommand(Guid Id, string? Note) : ICommand;
```

**`null` elements and `null` init properties are refused.**
```csharp
public sealed record TagCommand(List<string> Tags) : ICommand;     // {"tags":["a",null]} → 400, field "tags[1]"
public sealed record LabelCommand(List<string?> Labels) : ICommand; // null elements allowed

public sealed class RenameCommand : ICommand
{
    public string Name { get; init; } = default!;   // {} → 400, field "name" (was: the handler got null)
    public required string Title { get; init; }     // {} → 400, field "title"
    public int Version { get; init; }               // optional: say `required` if it must be sent
}
```

**One answer for a body that cannot be read.**
```text
// before (FastEndpoints)            {"reason":5}  → validation.binding.failed, field "reason", STJ message
//                                   {"reason":    → validation.binding.failed, field "reason"
// before (Minimal API)              {"reason":5}  → general.request.malformed, no field
// after (FastEndpoints, Minimal, MVC)
//                                   {"reason":5}  → general.request.malformed, field "reason", "The value is not of the expected type."
//                                   {"reason":    → general.request.malformed, no field, "The request body is not valid JSON."
```
```csharp
// before
if (KotoJson.MissingValues(exception) is { } missing) …
// after: every read failure, never null
IReadOnlyList<EnrichedError> errors = KotoJson.ErrorsFor(exception);
```

**FastEndpoints: query-string values are not required in the body; `ApplyKotoDefaults` is gone.**
```csharp
// before
app.UseKotoFastEndpoints(c => c.Endpoints.Configurator = ep =>
{
    KotoFastEndpointsConfig.ApplyKotoDefaults(ep);
    ep.Description(b => b.WithTags("shop"));
});
// after: the host's configurator runs after Koto's
app.UseKotoFastEndpoints(c => c.Endpoints.Configurator = ep => ep.Description(b => b.WithTags("shop")));
```

**The order of the behaviors is checked at start.**
```csharp
// before: compiled and started; an invalid command opened and rolled back a transaction
services.AddKotoApplication(o => o.AddLoggingBehavior().AddTransactionBehavior(), moduleA);
services.AddKotoApplication(o => o.AddValidationBehavior(), moduleB);
// after: "ValidationBehavior runs inside TransactionBehavior …" at start — one chain, in one call
services.AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), moduleA, moduleB);
```

**The dependency check no longer builds handlers.** No code change: a service that reads the request in its
constructor (`HttpCurrentUser(IHttpContextAccessor a)` with `a.HttpContext!.User`) no longer stops the start; a
handler's constructor does not run at start.

## Что поменять в скилле

- Противоречие про nullable (`SKILL.md:123` против `domain-as-spec.md:155`): правило одно — **тип говорит о присутствии**:
  `T?` может отсутствовать с `= null` и без него, проверяется механизмом (строгая привязка). Фраза «A nullable type alone
  does not make a value optional» в `domain-as-spec.md` относится только к валидатору (`MustBeValueObject` на `string?`
  требует значение) — переформулировать, чтобы не читалась как правило привязки.
- `dotnet-service.md:246`: убрать «A host that assigns `Config.Endpoints.Configurator` calls
  `KotoFastEndpointsConfig.ApplyKotoDefaults(ep)`» (метод удалён, композиция автоматическая); «Query-string parameters
  (GET) are not checked that way yet» уточнить: query-параметры POST/PUT в теле не обязательны, GET не проверяется.
  Добавить к рецепту Ф12: `using Koto.Application;` после file-scoped `namespace`.
- Таблица «What the build and the start already check»: добавить «behaviors out of order (Logging → Validation →
  Transaction, across all `AddKotoApplication` calls)», `null` в элементах `List<string>` и ненулевые `init`-свойства.
  Конвенцию о порядке в цепочке можно сократить до ссылки на проверку.
- Конвенция 20 (клиент ветвится по коду): сломанное тело — всегда `general.request.malformed`
  (`validation.binding.failed` удалить из скилла, если упоминается).
- `Must()`/`MustAsync()`: рецепт с `.WithErrorCode("ctx.entity.problem")`.
- Новое правило: значимое `init`-свойство команды-класса без `required` необязательно; обязательное — `required` или
  positional record.

## Чужие файлы

- `src/Koto.Application/README.md` — абзац о стартовых проверках (порядок behaviors, проверка без конструирования,
  запоминание провала). Раздел «Upgrading» не трогал, чтобы не конфликтовать с потоком tx-retry.
- `src/Koto.Application/Startup/ServiceGraph.cs` — новый файл в своей зоне (`Startup/**`).
- `src/Koto.Application/ServiceCollectionExtensions.cs` (свой): одна строка — `settings.Services ??= services`.
  Поток tx-retry может менять `AddTransactionBehavior` в том же файле; правки не пересекаются.
