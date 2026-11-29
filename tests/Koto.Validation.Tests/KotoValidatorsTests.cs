using AwesomeAssertions;
using FluentValidation;
using Koto.Domain;
using Koto.Validation;

namespace Koto.Validation.Tests;

public class KotoValidatorsTests
{
    // ── Value Object fakes ─────────────────────────────────────────────────────

    private sealed record EmailIsMalformed() : Error("test.email.malformed", "This does not look like an email address.");

    // A factory parses: it answers "is this string an email?" and is never asked about a missing one.
    private sealed class Email : ValueObject
    {
        public string Value { get; }
        private Email(string v) => Value = v;

        public static int Parsed { get; private set; }

        public static Result<Email> Create(string v)
        {
            Parsed++;
            return v.Contains('@') ? new Email(v) : new EmailIsMalformed();
        }

        protected override IEnumerable<object?> GetEqualityComponents() { yield return Value; }
    }

    private sealed record QuantityMustBePositive(int Actual)
        : Error("test.quantity.must-be-positive", "Quantity must be positive.");

    // Non-string source: value object created from an int.
    private sealed class Quantity : ValueObject
    {
        public int Value { get; }
        private Quantity(int v) => Value = v;

        public static Result<Quantity> Create(int v) =>
            v <= 0 ? new QuantityMustBePositive(v) : new Quantity(v);

        protected override IEnumerable<object?> GetEqualityComponents() { yield return Value; }
    }

    private sealed class Request
    {
        public string Email { get; init; } = "";
        public string? BackupEmail { get; init; }
        public int? Copies { get; init; }
        public IReadOnlyList<string> Cc { get; init; } = [];
        public Contact Contact { get; init; } = new();
    }

    private sealed class Contact
    {
        public string? Email { get; init; }
    }

    private sealed class RequestValidator : AbstractValidator<Request>
    {
        public RequestValidator() =>
            RuleFor(x => x.Email).MustBeValueObject(Email.Create);
    }

    // That a value may be absent is said here, in the open, by the name of the rule.
    private sealed class WholeRequestValidator : AbstractValidator<Request>
    {
        public WholeRequestValidator()
        {
            RuleFor(x => x.Email).MustBeValueObject(Email.Create);
            RuleFor(x => x.BackupEmail).MustBeValueObjectOrNull(Email.Create);
            RuleFor(x => x.Copies).MustBeValueObjectOrNull(Quantity.Create);
            RuleForEach(x => x.Cc).MustBeValueObject(Email.Create);
            RuleFor(x => x.Contact.Email).MustBeValueObjectOrNull(Email.Create);
        }
    }

    // FluentValidation's own condition says the same in more words; it keeps working.
    private sealed class WrittenWithWhenValidator : AbstractValidator<Request>
    {
        public WrittenWithWhenValidator() =>
            RuleFor(x => x.BackupEmail).MustBeValueObject(Email.Create).When(x => x.BackupEmail is not null);
    }

    // A nullable type alone does not make a value optional: nobody said it may be absent.
    private sealed class NothingSaidValidator : AbstractValidator<Request>
    {
        public NothingSaidValidator()
        {
            RuleFor(x => x.BackupEmail).MustBeValueObject(Email.Create);
            RuleFor(x => x.Copies).MustBeValueObject(Quantity.Create);
        }
    }

    private sealed class OrderLine { public int Quantity { get; init; } }

    private sealed class OrderLineValidator : AbstractValidator<OrderLine>
    {
        public OrderLineValidator() =>
            RuleFor(x => x.Quantity).MustBeValueObject(Quantity.Create);
    }

    // ── MustBeValueObject ──────────────────────────────────────────────────────

    [Fact]
    public void MustBeValueObject_passes_for_valid_value()
    {
        var result = new RequestValidator().Validate(new Request { Email = "a@b.com" });
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void MustBeValueObject_carries_structured_error_on_failure()
    {
        var expected = new EmailIsMalformed();

        var result = new RequestValidator().Validate(new Request { Email = "" });

        result.IsValid.Should().BeFalse();
        var failure = result.Errors.Should().ContainSingle().Subject;
        failure.ErrorMessage.Should().Be(expected.Message);
        failure.ErrorCode.Should().Be(expected.Code);
        failure.CustomState.Should().BeOfType<EmailIsMalformed>();
        failure.PropertyName.Should().Be("Email");
    }

    [Fact]
    public void MustBeValueObject_reports_a_missing_value_itself_and_does_not_ask_the_factory()
    {
        var parsedBefore = Email.Parsed;

        var result = new RequestValidator().Validate(new Request { Email = null! });

        var failure = result.Errors.Should().ContainSingle().Subject;
        failure.CustomState.Should().BeOfType<Errors.General.ValueIsRequired>();
        failure.ErrorCode.Should().Be("general.value.is-required");
        failure.PropertyName.Should().Be("Email");
        Email.Parsed.Should().Be(parsedBefore);
    }

    // ── A value that may be absent: there or not, but when it is there it must be valid ──────────

    private static Request Valid => new() { Email = "a@b.com" };

    [Fact]
    public void An_optional_value_may_be_absent()
    {
        new WholeRequestValidator().Validate(Valid).IsValid.Should().BeTrue();
    }

    [Fact]
    public void An_optional_value_that_is_there_must_be_valid()
    {
        var validator = new WholeRequestValidator();

        validator.Validate(new Request { Email = "a@b.com", BackupEmail = "b@c.com" }).IsValid.Should().BeTrue();

        var failure = validator.Validate(new Request { Email = "a@b.com", BackupEmail = "nope" }).Errors.Should().ContainSingle().Subject;
        failure.CustomState.Should().BeOfType<EmailIsMalformed>();
        failure.PropertyName.Should().Be("BackupEmail");
    }

    [Fact]
    public void An_optional_number_follows_the_same_rule()
    {
        var validator = new WholeRequestValidator();

        validator.Validate(new Request { Email = "a@b.com", Copies = 2 }).IsValid.Should().BeTrue();

        var failure = validator.Validate(new Request { Email = "a@b.com", Copies = 0 }).Errors.Should().ContainSingle().Subject;
        failure.CustomState.Should().BeOfType<QuantityMustBePositive>().Which.Actual.Should().Be(0);
        failure.PropertyName.Should().Be("Copies");
    }

    [Fact]
    public void A_required_value_next_to_optional_ones_is_still_required()
    {
        var failure = new WholeRequestValidator().Validate(new Request { Email = null! }).Errors.Should().ContainSingle().Subject;

        failure.CustomState.Should().BeOfType<Errors.General.ValueIsRequired>();
        failure.PropertyName.Should().Be("Email");
    }

    [Fact]
    public void An_optional_value_of_a_nested_object_may_be_absent_too()
    {
        var validator = new WholeRequestValidator();

        validator.Validate(new Request { Email = "a@b.com", Contact = new Contact { Email = null } }).IsValid.Should().BeTrue();
        validator.Validate(new Request { Email = "a@b.com", Contact = new Contact { Email = "nope" } }).Errors.Should().ContainSingle()
            .Which.PropertyName.Should().Be("Contact.Email");
    }

    [Fact]
    public void Every_element_of_a_list_of_required_values_is_checked()
    {
        var result = new WholeRequestValidator().Validate(new Request { Email = "a@b.com", Cc = ["c@d.com", null!, "nope"] });

        result.Errors.Select(e => (e.PropertyName, e.CustomState!.GetType())).Should().Equal(
            ("Cc[1]", typeof(Errors.General.ValueIsRequired)),
            ("Cc[2]", typeof(EmailIsMalformed)));
    }

    // The shape the README shows for a handler: parse the optional value only when it is there.
    private static Result<string> BackupOf(string? backup)
    {
        var parsed = backup is null ? null : Email.Create(backup);
        if (parsed is { IsFailure: true }) return parsed.Errors;

        return parsed?.Value.Value ?? "no backup address";
    }

    [Fact]
    public void A_handler_parses_an_optional_value_only_when_it_is_there()
    {
        BackupOf(null).Value.Should().Be("no backup address");
        BackupOf("b@c.com").Value.Should().Be("b@c.com");
        BackupOf("nope").Should().Match<Result<string>>(r => r.IsFailure && r.FirstError is EmailIsMalformed);
    }

    [Fact]
    public void MustBeValueObjectOrNull_does_not_ask_the_factory_about_a_missing_value()
    {
        var parsedBefore = Email.Parsed;

        new WholeRequestValidator().Validate(Valid).IsValid.Should().BeTrue();

        Email.Parsed.Should().Be(parsedBefore + 1, "only the required Email was there to parse");
    }

    [Fact]
    public void The_same_rule_can_be_written_with_When()
    {
        var validator = new WrittenWithWhenValidator();

        validator.Validate(new Request { BackupEmail = null }).IsValid.Should().BeTrue();
        validator.Validate(new Request { BackupEmail = "nope" }).Errors.Should().ContainSingle()
            .Which.CustomState.Should().BeOfType<EmailIsMalformed>();
    }

    [Fact]
    public void A_nullable_property_is_required_until_the_validator_says_it_may_be_absent()
    {
        var result = new NothingSaidValidator().Validate(new Request { Email = "a@b.com" });

        result.Errors.Select(e => (e.PropertyName, e.ErrorCode)).Should().Equal(
            ("BackupEmail", "general.value.is-required"),
            ("Copies", "general.value.is-required"));
    }

    [Fact]
    public void MustBeValueObject_works_for_non_string_source()
    {
        var result = new OrderLineValidator().Validate(new OrderLine { Quantity = -1 });

        result.IsValid.Should().BeFalse();
        result.Errors[0].ErrorCode.Should().Be("test.quantity.must-be-positive");
        result.Errors[0].CustomState.Should().BeOfType<QuantityMustBePositive>().Which.Actual.Should().Be(-1);
    }

    // ── MustBePresent ──────────────────────────────────────────────────────────

    private sealed class Basket
    {
        public IReadOnlyList<string> Items { get; init; } = [];
        public string? Note { get; init; }
    }

    private sealed class BasketValidator : AbstractValidator<Basket>
    {
        public BasketValidator()
        {
            RuleFor(x => x.Items).MustBePresent();
            RuleFor(x => x.Items).ListMustContainNumberOfItems(1, 3);
        }
    }

    [Fact]
    public void MustBePresent_reports_a_missing_value_as_required_and_nothing_else()
    {
        var result = new BasketValidator().Validate(new Basket { Items = null! });

        var failure = result.Errors.Should().ContainSingle().Subject;
        failure.ErrorCode.Should().Be("general.value.is-required");
        failure.CustomState.Should().BeOfType<Errors.General.ValueIsRequired>();
        failure.PropertyName.Should().Be("Items");
    }

    [Fact]
    public void MustBePresent_accepts_any_value_that_is_there_even_an_empty_one()
    {
        var empty = new BasketValidator().Validate(new Basket { Items = [] });

        empty.Errors.Should().ContainSingle().Which.CustomState.Should().BeOfType<Errors.General.CollectionIsTooSmall>();
    }

    [Fact]
    public void ListMustContainNumberOfItems_leaves_a_missing_list_to_MustBePresent()
    {
        var validator = new InlineValidator<Basket>();
        validator.RuleFor(x => x.Items).ListMustContainNumberOfItems(1, 3);

        var act = () => validator.Validate(new Basket { Items = null! });

        act.Should().NotThrow();
        act().IsValid.Should().BeTrue();
    }

    // ── ListMustContainNumberOfItems ───────────────────────────────────────────

    private sealed class ListRequest { public List<string> Tags { get; init; } = []; }

    private sealed class ListValidator : AbstractValidator<ListRequest>
    {
        public ListValidator() =>
            RuleFor(x => x.Tags).ListMustContainNumberOfItems(min: 1, max: 3);
    }

    [Fact]
    public void ListMustContainNumberOfItems_passes_for_valid_count()
    {
        var result = new ListValidator().Validate(new ListRequest { Tags = ["a", "b"] });
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public void ListMustContainNumberOfItems_fails_when_too_small()
    {
        var expected = new Errors.General.CollectionIsTooSmall(1, 0);

        var result = new ListValidator().Validate(new ListRequest { Tags = [] });

        result.IsValid.Should().BeFalse();
        result.Errors[0].ErrorMessage.Should().Be(expected.Message);
        result.Errors[0].ErrorCode.Should().Be(expected.Code);
        result.Errors[0].CustomState.Should().Be(expected);
    }

    [Fact]
    public void ListMustContainNumberOfItems_fails_when_too_large()
    {
        var expected = new Errors.General.CollectionIsTooLarge(3, 4);

        var result = new ListValidator().Validate(new ListRequest { Tags = ["a", "b", "c", "d"] });

        result.IsValid.Should().BeFalse();
        result.Errors[0].ErrorMessage.Should().Be(expected.Message);
        result.Errors[0].ErrorCode.Should().Be(expected.Code);
    }
}
