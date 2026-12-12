# Раунд 4, поток endpoint-form (A1, A3)

Ветка `fix/rv4-endpoint-form` от `fix/review-2026-12` (`22a0821`). Бриф: `docs/koto-review-2026-12/fix4-briefs/endpoint-form.md`,
решения A1 и A3 из `owner-decisions-4.md`. Итоговые сигнатуры записаны в `fix4-briefs/form-proposal.md`, раздел «Итог
реализации». Ничего не запушено.

## Что сделано

1. **Шаги у всех форм команды** (`src/Koto.Api.FastEndpoints/Endpoints`). У `CommandEndpoint<TCommand>`,
   `<TCommand, TResult>`, `MappedCommandEndpoint<TRequest, TCommand>`, `<TRequest, TCommand, TResult>` и двух новых
   форм с исходом есть виртуальные `CheckAsync(command, ct)` (по умолчанию `AppResult.Ok`; отказ — ответ, команда не
   отправляется) и `AfterAsync(command, result, ct)` (после фиксации, до ответа; видит команду и результат, успех или
   отказ; исключение пишется как Error с именем эндпоинта, ответ не меняется). `HandleAsync` по-прежнему запечатан.
2. **Форма с исходом.** `Koto.Domain.Outcome` (`abstract record`, `Outcome.Unanswered(outcome)`),
   `CommandEndpoint<TCommand, TOutcome, TResult>` и `MappedCommandEndpoint<TRequest, TCommand, TOutcome, TResult>` с
   абстрактным `Answer(TOutcome) → AppResult<TResult>` — чистое отображение; отказ команды уходит как есть, без
   `Answer`. Ответ 204 для команды с исходом: маркер `Koto.Api.AspNetCore.NoBody` (`TResult = NoBody`,
   `OtpSent => NoBody.Value`). Отдельная форма не понадобилась: её арности заняты.
3. **Minimal API и MVC.** `ToHttpResult(Async)` / `ToActionResult(Async)` с `answer: Func<TOutcome, AppResult<TResult>>`.
   Успех `NoBody` везде отвечает 204 (`ResolveStatusCode` тоже). Второй рубеж: исход в теле успеха (старая форма,
   маппер без `answer:`) — исключение «an outcome is not an answer» и 500 вместо исхода клиенту.
4. **KOTO009, KOTO010** (`src/Koto.Analyzers/OutcomeAnswerAnalyzer.cs`, ошибки). KOTO009: `Answer` эндпоинта с
   исходом, лямбда в `answer:` и любой метод формы ответа (один параметр абстрактного исхода, `AppResult<T>` в ответ)
   называют каждый конкретный исход в шаблоне типа; `_` и `default` не считаются. Тот же id — правило владельца:
   конкретный исход `sealed` и лежит в одной сборке с базовым. KOTO010: старая форма с исходом в `TResult`, маппер
   без `answer:` на исходе. Анализатор проверяет и сам репозиторий: два намеренно неправильных эндпоинта в тестах
   закрыты `#pragma` (проверено, что без них сборка падает с KOTO009 и KOTO010).
5. **Карта домена** (`src/Koto.Testing`). У команды с исходом строка `Outcomes: …`; отказы `CheckAsync` и `Answer`
   эндпоинтов и метода или лямбды `answer:` Minimal API/MVC — строки таблицы ответов с источником `endpoint` (проверка до
   валидаторов и хендлера, ответ на исход — после). Исход не попадает в «Domain services and facts». Фикстура
   `tests/Fixtures/SignIns`, тесты `DomainMapOutcomesTests`.
6. **A3.** `IDomainEventHandler<TEvent>` без `in`; стартовая проверка отказывает обработчику `DomainEvent`, абстрактного
   события или интерфейса (имя обработчика, имя события, «handle each concrete event»). Карта уже показывала только
   точный тип (поток testing-map), тест `AuditEveryEvent` остаётся.
7. **Пример с промокодом** (`samples/Shop`). `Order.ApplyPromoCode(PromoCode?) → Result<PromoCodeOutcome>`:
   `PromoCodeApplied` / `PromoCodeUnknown(AttemptsLeft)` (неизвестный код считается и сохраняется), отказы
   `OrderAlreadyCancelled` и `PromoCodesLocked` после трёх неизвестных. `ApplyPromoCodeEndpoint`: `CheckAsync` берёт
   «догадку» клиента (5 в минуту по адресу) и отдаёт её `RegisterForDispose`; `AfterAsync` оставляет её только для
   неизвестного кода; `Answer`: `PromoCodeApplied` → 200 `{discountPercent}`, `PromoCodeUnknown` → 404
   `shop.promo-code.not-found` с `attemptsLeft`. Тесты: сценарий в `Shop.Tests`, HTTP в
   `Shop.Behaviour.Tests/PromoCodeEndpointTests.cs`, в том числе рецепт «догадка вернулась, когда команда бросила»
   (`#region snippet:release-on-exception`). Карта Shop перегенерирована.
8. **Проверка формы на Identity.** Шесть эндпоинтов Задачи 16 и `refresh` Задачи 15 записаны без своего базового класса:
   `tests/Koto.Api.FastEndpoints.Tests/IdentityForm/` (14 тестов). Подробности ниже.

Тесты шагов: `CommandStepsTests` (17), `OutcomeAnswerTests` в AspNetCore (10), `OutcomeAnswerTests` анализаторов (8),
`KotoStartupChecksTests` (+2), `DomainMapOutcomesTests` (3).

## Проверка формы: шесть эндпоинтов Identity

План: `repos/identity/docs/superpowers/plans/2026-12-11-identity-service.md`, Задачи 14–16. Записаны все шесть, без
`GuardedEndpoint`:

| Метод | Форма | `CheckAsync` | `AfterAsync` |
|---|---|---|---|
| `register` | `CommandEndpoint<RegisterUserCommand>` (204) | предел по IP + место в очереди хэширования | — |
| `login` | `CommandEndpoint<SignInCommand, TokenPair>` (200) | `AdmitSignInAsync` → поле `_attempt`, `RegisterForDisposeAsync(_attempt)`, место в очереди | `SettleAsync` по `result.FirstError.Inner` |
| `resend-confirmation` | `CommandEndpoint<RequestEmailConfirmationCommand>` | `AdmitEmailRequestAsync` | — |
| `forgot-password` | `CommandEndpoint<RequestPasswordResetCommand>` | `AdmitEmailRequestAsync` | — |
| `reset-password` | `CommandEndpoint<ResetPasswordCommand>` | место в очереди | — |
| `change-password` | `MappedCommandEndpoint<ChangePasswordRequest, ChangePasswordCommand>` | `AdmitPasswordCheckAsync` по `email` токена, очередь | `SettleAsync` |
| `refresh` | `CommandEndpoint<RefreshSessionCommand, RefreshOutcome, TokenPair>` | — | — (`Answer`: `ReuseDetected` → 401) |

- Пять из шести остались командами без исхода с 204, как требовал A1.
- Общий код — два помощника расширения (`Refuse` с `Retry-After`, `EnterHashingAsync`), не базовый класс.
  `Retry-After` ставится в `CheckAsync` на `HttpContext.Response.Headers` и доходит до ответа с конвертом.
- `AfterAsync` из плана получал `result == null` при исключении команды; здесь этот случай закрывает
  `RegisterForDisposeAsync(attempt)`: попытка, которую `AfterAsync` не рассчитал, при завершении ответа считается
  `NotDone`. Очередь хэширования отпускается так же — после ответа, как в плане.
- Проверено тестами: шестая попытка после пяти неверных — 429 с `Retry-After` даже с верным паролем; верный пароль
  сбрасывает пару; `EmailIsNotConfirmed` считается верным паролем; исключение команды возвращает оба места и место в
  очереди; полная очередь — 429 без учёта неудачи; неверный текущий пароль считается неудачей, `Caller` из токена;
  одиннадцатый запрос с адреса — 429 для `register`, `resend-confirmation`, `forgot-password`; хэширующие методы
  ждут место; `refresh` с повторным токеном — 401 `identity.refresh-token-reuse.unauthorized`.
- Для Identity меняется одно: `RefreshOutcome.ToAnswer()` из Задачи 8 не проходит KOTO009 (в `Answer` нет ни одного
  шаблона) — switch переезжает в `Answer` эндпоинта. См. развилку 1.

## Ломающие изменения

**`IDomainEventHandler<TEvent>` is invariant; a handler of a base event stops the start.**

```csharp
// before: compiled and registered, never called
public sealed class AuditEveryEvent : IDomainEventHandler<DomainEvent> { … }

// after: the start reports "AuditEveryEvent handles Koto.Domain.DomainEvent, an abstract event: … handle each
// concrete event with its own IDomainEventHandler<TEvent>". Write one handler per concrete event:
public sealed class AuditTheOrderPlaced : IDomainEventHandler<OrderPlaced> { … }
```

**An outcome is not an answer (KOTO010).** New concept, so only code that already returned an `Outcome` type breaks —
there is none before this version. A command whose ending must commit and still be a refusal to the client:

```csharp
// before (preview.9): the refusal rolled the counter back, or the service wrote its own Endpoint<…>
public sealed class SignInEndpoint : Endpoint<SignInCommand, TokenPairDto> { /* HandleAsync sends, counts, answers */ }

// after
public sealed record SignInCommand(string Email, string Password) : ICommand<SignInOutcome>;

public sealed class SignInEndpoint : CommandEndpoint<SignInCommand, SignInOutcome, TokenPairDto>
{
    public override void Configure() => Post("/sign-in");

    protected override AppResult<TokenPairDto> Answer(SignInOutcome outcome) => outcome switch
    {
        SignedIn signedIn => signedIn.Tokens.ToDto(),
        WrongPassword wrong => new WrongCredentials(wrong.AttemptsLeft),
        _ => throw Outcome.Unanswered(outcome),
    };
}
```

**A hand-written endpoint that only added a step around the command** (not breaking, a migration hint):

```csharp
// before: Endpoint<TRequest> with HandleAsync → limiter → dispatcher.SendAsync → limiter → result.ToHttpResult(HttpContext)
// after
public sealed class RegisterEndpoint(AttemptGuard guard) : CommandEndpoint<RegisterUserCommand>
{
    public override void Configure() => Post("/auth/register");

    protected override async Task<AppResult> CheckAsync(RegisterUserCommand command, CancellationToken ct) =>
        await guard.AdmitRegistrationAsync(HttpContext.ClientAddress(), ct) is { } refusal ? refusal : AppResult.Ok;
}
```

Внутреннее (не публичное): `EndpointResultExtensions.SendDispatchAsync(Task<…>)` → `SendAppResultAsync(result)`.

## Что поменять в скилле

- В разделе об эндпоинтах: «`HandleAsync` запечатан; шаги границы HTTP — `CheckAsync` (до команды, отказ — ответ) и
  `AfterAsync` (после фиксации, видит команду и результат; исключение пишется в лог, ответ не меняется). Взятое в
  `CheckAsync` и нужное вернуть при исключении — `HttpContext.Response.RegisterForDispose(…)`; `AfterAsync` отмечает,
  что оставить». Пример — `#region snippet:outcome-endpoint` в `samples/Shop/Shop.Api/Endpoints/Endpoints.cs`.
- Строка «чего не класть в шаги»: последовательность команд, внешние вызовы с компенсацией, всё, что должно пережить
  сбой процесса; одиночный вызов без последствий для базы (Redis-счётчик, лимитер) — можно. Шаг «после» не часть правила.
- Раздел «Исход»: когда отказ должен что-то сохранить — команда успешна с исходом (`Outcome`, `sealed` наследники в той
  же сборке), эндпоинт `CommandEndpoint<TCommand, TOutcome, TResult>` с `Answer`; `NoBody` для 204; Minimal API/MVC —
  `answer:` методом. Сниппеты: `snippet:outcomes`, `snippet:outcome`, `snippet:outcome-handler`, `snippet:outcome-test`,
  `snippet:release-on-exception`.
- Таблица анализаторов: `KOTO009`, `KOTO010` (тексты — `src/Koto.Domain/README.md`, раздел Analyzers).
- Чеклист: «обработчик доменного события — на конкретное событие; обработчик базового типа не стартует (A3)».
- Карта домена: `Outcomes:` и источник `endpoint`; сборку API надо передать карте (развилка 3).
- Миграция (для `docs/migrations`): ломающее изменение A3 и подсказка про свой `Endpoint<…>` со шагами (выше).

## Развилки

1. **Ошибки, которые строит только эндпоинт, тест «не называет».** `ErrorCatalog.ShouldBeCovered` засчитывает
   `BeFailureWith<T>` / `HaveError<T>` / `Fails<T>` на `AppResult`, а ответ эндпоинта виден только по HTTP. Поправка «в»
   кладёт ошибки отказа в домен, и тогда `Every_error_is_named_by_a_test` падает. В Shop ошибки ответа
   (`PromoCodeNotFound`, `TooManyPromoCodeGuesses`) лежат в Shop.Api рядом с эндпоинтом и проверяются HTTP-тестом.
   Варианты: (а) так и оставить: ошибки границы HTTP живут в сборке API; (б) научить `ShouldBeCovered` HTTP-проверке
   (например, `response.Should().BeRefusalWith<T>()` в Koto.Testing.Integration); (в) `Answer` как статический метод,
   который тест вызывает и проверяет `BeFailureWith<T>` (но тогда это второй способ писать ответ). Identity упирается в
   то же: `RefreshTokenReuseDetected` после переезда switch в `Answer` назовёт только HTTP-тест.
2. **Абстрактный промежуточный исход засчитывается за своих потомков** (`Blocked => …` покрывает `AccountLocked` и
   `AccountDisabled`). Предложение требовало назвать каждый. Сделал мягче: автор, назвавший промежуточный тип, сам решил
   отвечать всем его потомкам одинаково. Строгий вариант — одна строка в анализаторе.
3. **Карта Shop не видит эндпоинт.** Тест карты — сниппет `koto/domain-map`, синхронизированный в скилл и README; я его не
   менял (скилл — зона интегратора), поэтому строк `endpoint` в карте Shop нет. Если владелец согласен: добавить
   `typeof(ApplyPromoCodeEndpoint).Assembly` в `ArchitectureTests.The_domain_map_is_up_to_date` (Shop.Tests получит ссылку
   на Shop.Api) и перегенерировать скилл.
4. **Метод-группа в `answer:` проверяется по форме, а не по использованию.** Читать тело метода из другого файла
   анализатор не может (RS1030 запрещает `GetSemanticModel`), поэтому KOTO009 проверяет каждый метод с одним
   параметром абстрактного исхода, возвращающий `AppResult<T>`. Ложное срабатывание возможно на помощнике такой формы,
   который нарочно отвечает не на всё; в Koto и примерах таких нет.
5. **Shop.WithoutKoto без промокода.** Пример «тот же сервис без Koto» теперь отстаёт на одну функцию; общие
   поведенческие тесты не трогал, тесты промокода — только для Shop. Добавить промокод в Shop.WithoutKoto — отдельная работа.

## Расхождения

- `python3 scripts/check-skill-names.py` падает и на базе `22a0821`: скилл называет `FakeRepository<,>` и
  `FakeIntegrationEventPublisher`, которых в `src/` уже нет (удалены другими потоками). Скилл — зона интегратора.
- ADR-040 (`adr/ADR-040-…md`, строки 68 и 294) показывает `IDomainEventHandler<in TEvent>`; ADR — история, не правил.

## Чужие файлы

- `Koto.slnx` — добавлена фикстура `tests/Fixtures/SignIns`.
- `tests/Fixtures/EventRules/Events.cs` — три обработчика неконкретных событий для A3.
- `tests/Koto.Analyzers.Tests/Analyzed.cs` — новый анализатор в списке и параметр `library` (вторая сборка для правила
  «исход в другой сборке»); `HandlerDependencyTests.cs` — заглушка `IDomainEventHandler` без `in`.
- `src/Koto.Application/DomainEvents/*` и `src/Koto.Application/README.md` — A3 (владение по брифу).
- `src/Koto.Api.AspNetCore/Results/*`, README пакетов Domain, Application, Api.AspNetCore, Api.FastEndpoints, Testing.
- `docs/koto-review-2026-12/fix4-briefs/form-proposal.md` — раздел «Итог реализации» (корень, не коммитил).

## Что удалено

- `EndpointResultExtensions.SendDispatchAsync` (оба варианта) — заменены `SendAppResultAsync`; формы запросов перешли на
  него же.
- `src` без README: +827 / −56 строк (`git diff 22a0821 --numstat -- src`): анализатор 295, формы эндпоинтов и общий
  ответ 269 / 41, Minimal API и MVC с `NoBody` 109 / 8, карта 104 / 4, `Outcome` 30, A3 20 / 3.

## Проверки

- `dotnet build Koto.slnx` — без предупреждений.
- `dotnet test Koto.slnx` — 1240 пройдено, 1 пропущен, 0 упало (на базе 1180).
- `python3 scripts/sync-snippets.py --check` — «out of date: nothing».
- `python3 scripts/check-skill-names.py` — падает как на базе (см. «Расхождения»).

## Решения владельца 5

База — `fix/review-2026-12` @ `b55075a` (1291 тест зелёный). Пункты 7, 8, 9 (`owner-decisions-5.md`), развилки 1–3 выше
закрыты ими.

### 7. HTTP-проверка отказа, ошибки отказа Shop в домене

- `Koto.Testing.Integration`: `response.Should().BeRefusalWith<TError>()` (`RefusalAssertions.cs`, 74 строки). Ответ не
  успешен, первая ошибка конверта — с кодом `TError`; `Which` — эта ошибка как `JsonElement` (`code`, `message`, `field`,
  `details`). Тело читается в буфер, повторное чтение в тесте работает. Сообщения: «…but it succeeded with 200.», «…but 500
  has no envelope with errors.», «…but its first error is meetups.title.blank (400).». Статус проверка не сверяет: его
  тест пишет строкой рядом (`response.StatusCode.Should().Be(…)`), как и раньше.
- Код ошибки по типу берётся у `ErrorCatalog` (тот же разбор, что у каталога): `Koto.Testing.Integration` теперь ссылается
  на `Koto.Testing` (и через него на AwesomeAssertions), `Koto.Testing` открывает `internal` для `Koto.Testing.Integration`.
- `ErrorCatalog.ShouldBeCovered` засчитывает `BeRefusalWith<T>` (сборка `Koto.Testing.Integration` распознаётся по имени:
  `Koto.Testing` на неё не ссылается). Текст отказа проверки называет и HTTP-вариант.
- Shop: `PromoCodeNotFound` и `TooManyPromoCodeGuesses` переехали из Shop.Api в `Shop.Domain/Orders/PromoCodes.cs`
  (поправка «в»); `PromoCodeErrors.cs` удалён. HTTP-тесты промокода (`PromoCodeEndpointTests`) переехали из
  Shop.Behaviour.Tests в Shop.Tests — `ShouldBeCovered` читает одну сборку тестов, а общие сценарии Shop.Behaviour.Tests
  гоняются и против Shop.WithoutKoto, где промокода нет. Shop.Tests получил ссылки на Shop.Api,
  Microsoft.AspNetCore.Mvc.Testing и Koto.Testing.Integration. Сниппет `release-on-exception` теперь в samples/Shop.
- Тесты: `RefusalAssertionsTests` (5: проходит и отдаёт ошибку, успех, другая первая ошибка, не конверт, засчитывается
  покрытием), Shop `Every_error_is_named_by_a_test` зелёный с ошибками в домене.

### 8. KOTO009 строго

Абстрактный промежуточный исход больше не засчитывается за потомков: `Blocked => …` даёт KOTO009 на `AccountLocked` и
`AccountDisabled`. Один ответ на несколько — `AccountLocked or AccountDisabled =>`. Сообщение: «Name it in a pattern
('X … =>'); '_', 'default' and an abstract outcome do not count.» Тест `An_abstract_outcome_between_does_not_answer_its_descendants`;
README Koto.Domain (строка KOTO009) и Koto.Api.FastEndpoints поправлены.

### 9. Карта Shop видит эндпоинт

`ArchitectureTests.The_domain_map_is_up_to_date` получил `typeof(ApplyPromoCodeEndpoint).Assembly`, карта
перегенерирована: у `ApplyPromoCodeCommand` строки `TooManyPromoCodeGuesses` (429) и `PromoCodeNotFound` (404) с
источником `endpoint`, обе ошибки — в каталоге ошибок. Сниппет README Koto.Testing синхронизирован.

### Ломающие изменения (для `docs/migrations`)

KOTO009 is stricter: an abstract outcome between the concrete ones and the base no longer answers its descendants.

Before:
```csharp
protected override AppResult<TokenDto> Answer(SignInOutcome outcome) => outcome switch
{
    SignedIn signedIn => new TokenDto(signedIn.Token),
    Blocked => new AccountIsBlocked(),            // covered AccountLocked and AccountDisabled
    _ => throw Outcome.Unanswered(outcome),
};
```
After:
```csharp
protected override AppResult<TokenDto> Answer(SignInOutcome outcome) => outcome switch
{
    SignedIn signedIn => new TokenDto(signedIn.Token),
    AccountLocked or AccountDisabled => new AccountIsBlocked(),
    _ => throw Outcome.Unanswered(outcome),
};
```

New: an error only an endpoint answers is named by its HTTP test and counts for `ErrorCatalog.ShouldBeCovered`:
```csharp
response.Should().BeRefusalWith<PromoCodeNotFound>();   // using Koto.Testing.Integration;
```
`Koto.Testing.Integration` now depends on `Koto.Testing`.

### Что поменять в скилле

- `skills/koto/references/domain-as-spec.md:241` — строка теста карты (вручную, не сниппет):
  ```csharp
  [Fact] public void The_domain_map_is_up_to_date() => DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Order).Assembly, typeof(PlaceOrderHandler).Assembly, typeof(ApplyPromoCodeEndpoint).Assembly]);
  ```
  и после абзаца: «Give the map the API assembly too: then a command's answers include what its endpoint refuses with
  (`CheckAsync`) and answers to each outcome (`Answer`), marked `endpoint`.»
- там же, `:244` — «`ShouldBeCovered` counts an error named (by type or by code) in a test that runs, including an HTTP
  refusal `response.Should().BeRefusalWith<T>()` (Koto.Testing.Integration). An error only an endpoint answers lives in the
  domain with the others and is covered by its HTTP test.»
- В разделе об исходах (тексты из «Что поменять в скилле» выше): «Name every concrete outcome; an abstract one between
  them does not count (`AccountLocked or AccountDisabled =>`).» — вместо фразы о промежуточном типе, если она уже перенесена.

### Развилки

Новых нет. Одно решение по ходу: `BeRefusalWith<T>` не сверяет HTTP-статус с кодом (класс статуса выводит сам Koto
из кода, отдельная проверка была бы второй) — статус тест пишет сам.

### Проверки (решения 5)

- `dotnet build Koto.slnx` — без предупреждений.
- `dotnet test Koto.slnx` — 1297 пройдено, 1 пропущен, 0 упало (на базе 1291: +5 `RefusalAssertionsTests`, +1 KOTO009).
- `python3 scripts/sync-snippets.py --check` — «out of date: nothing».
- `python3 scripts/check-skill-names.py` — падает как на базе `b55075a`: `FakeRepository`, `FakeIntegrationEventPublisher`
  в `skills/koto/references/dotnet-service.md:46` и `workflow.md:31` (скилл — зона интегратора).
- `src` без README: +23 / −18 в существующих файлах и новый `RefusalAssertions.cs` (74).
