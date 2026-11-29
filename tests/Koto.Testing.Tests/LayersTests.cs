using System.Reflection;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Testing.Architecture;

namespace Koto.Testing.Tests;

public class LayersTests
{
    private static readonly Assembly Pure = typeof(PureDomain.Orders.Order).Assembly;
    private static readonly Assembly Leaky = typeof(LeakyDomain.Domain.Customer).Assembly;

    // ── A domain in its own project ────────────────────────────────────────────

    [Fact]
    public void A_domain_that_references_only_Koto_Domain_is_pure()
    {
        var act = () => Layers.DomainShouldBePure(Pure);

        act.Should().NotThrow();
    }

    [Fact]
    public void An_event_sourced_domain_needs_no_storage_package()
    {
        Pure.GetReferencedAssemblies().Select(r => r.Name)
            .Should().Contain("Koto.Domain")
            .And.NotContain(name => name!.StartsWith("Koto.EventSourcing") || name.StartsWith("Marten"));
        typeof(PureDomain.Accounts.Account).BaseType!.Assembly.Should().BeSameAs(typeof(Error).Assembly);
    }

    [Fact]
    public void Koto_Domain_itself_is_pure()
    {
        var act = () => Layers.DomainShouldBePure(typeof(Error).Assembly);

        act.Should().NotThrow();
    }

    [Fact]
    public void A_leaky_domain_is_reported_with_every_reference_it_must_not_have()
    {
        var act = () => Layers.DomainShouldBePure(Leaky);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*LeakyDomain*")
            .WithMessage("*Koto.Application*")
            .WithMessage("*Microsoft.Extensions.Logging.Abstractions*")
            .WithMessage("*System.Text.Json*");
    }

    [Fact]
    public void The_report_says_how_to_allow_a_reference_on_purpose()
    {
        var act = () => Layers.DomainShouldBePure(Leaky);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Layers.DomainShouldBePure(*, \"*\")*");
    }

    [Fact]
    public void An_explicitly_allowed_reference_is_accepted_and_the_rest_is_still_reported()
    {
        var allowAll = () => Layers.DomainShouldBePure(
            Leaky, "Koto.Application", "Microsoft.Extensions.Logging.Abstractions", "System.Text.Json");
        var allowOne = () => Layers.DomainShouldBePure(Leaky, "System.Text.Json");

        allowAll.Should().NotThrow();
        allowOne.Should().Throw<InvalidOperationException>()
            .WithMessage("*Koto.Application*")
            .Where(e => !e.Message.Contains(" - System.Text.Json"));
    }

    [Fact]
    public void An_allowed_name_covers_its_sub_assemblies_but_not_look_alikes()
    {
        var bySegment = () => Layers.DomainShouldBePure(Leaky, "Koto.Application", "Microsoft.Extensions", "System.Text.Json");
        var lookAlike = () => Layers.DomainShouldBePure(Leaky, "Koto.Application", "Microsoft.Ext", "System.Text.Json");

        bySegment.Should().NotThrow();
        lookAlike.Should().Throw<InvalidOperationException>().WithMessage("*Microsoft.Extensions.Logging.Abstractions*");
    }

    // ── A domain that shares its project with other layers ─────────────────────

    [Fact]
    public void A_pure_namespace_of_a_mixed_assembly_passes()
    {
        var act = () => Layers.DomainNamespaceShouldBePure(Leaky, "LeakyDomain.Clean");

        act.Should().NotThrow();
    }

    [Fact]
    public void A_namespace_is_reported_when_a_type_reaches_into_another_layer_of_the_same_assembly()
    {
        var act = () => Layers.DomainNamespaceShouldBePure(Leaky, "LeakyDomain.Domain");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Shipment*LeakyDomain.Persistence.ShipmentRow*");
    }

    [Fact]
    public void A_namespace_is_reported_when_a_type_exposes_a_type_of_a_forbidden_assembly()
    {
        var act = () => Layers.DomainNamespaceShouldBePure(Leaky, "LeakyDomain.Domain");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Customer*Koto.Application.IUnitOfWork*")
            .WithMessage("*Customer*Microsoft.Extensions.Logging.ILogger*")
            .WithMessage("*Customer*System.Text.Json.Serialization.JsonPropertyNameAttribute*");
    }

    [Fact]
    public void A_namespace_without_types_is_an_error_not_a_silent_pass()
    {
        var act = () => Layers.DomainNamespaceShouldBePure(Leaky, "LeakyDomain.Domian");

        act.Should().Throw<ArgumentException>().WithMessage("*LeakyDomain.Domian*");
    }

    [Fact]
    public void A_whole_pure_assembly_also_passes_the_namespace_check()
    {
        var act = () => Layers.DomainNamespaceShouldBePure(Pure, "PureDomain");

        act.Should().NotThrow();
    }

    // ── Any layer: references it must not have ─────────────────────────────────

    [Fact]
    public void ShouldNotReference_reports_a_forbidden_reference()
    {
        var act = () => Layers.ShouldNotReference(Leaky, "Koto.Application", "Marten");

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*LeakyDomain*")
            .WithMessage("*Koto.Application*")
            .Where(e => !e.Message.Contains("Marten"));
    }

    [Fact]
    public void ShouldNotReference_passes_when_nothing_forbidden_is_referenced()
    {
        var act = () => Layers.ShouldNotReference(Pure, Layers.Infrastructure);

        act.Should().NotThrow();
    }

    [Fact]
    public void Infrastructure_names_the_usual_suspects_and_cannot_be_changed_by_a_caller()
    {
        Layers.Infrastructure.Should().Contain(["Microsoft.EntityFrameworkCore", "Marten", "Wolverine", "Microsoft.AspNetCore"]);

        Layers.Infrastructure[0] = "tampered";

        Layers.Infrastructure.Should().NotContain("tampered");
    }

    [Fact]
    public void Koto_Application_knows_no_infrastructure()
    {
        var act = () => Layers.ShouldNotReference(typeof(ICqrsDispatcher).Assembly, Layers.Infrastructure);

        act.Should().NotThrow();
    }
}
