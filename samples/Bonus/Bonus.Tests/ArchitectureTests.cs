using Bonus.Application.Transfers;
using Bonus.Domain.Accounts;
using Koto.Testing.Architecture;
using Koto.Testing.Catalog;

namespace Bonus.Tests;

public sealed class ArchitectureTests
{
    [Fact] public void The_domain_depends_on_nothing_but_Koto_Domain() => Layers.DomainShouldBePure(typeof(Account).Assembly);
    [Fact] public void The_use_cases_know_no_infrastructure() => Layers.ShouldNotReference(typeof(TransferPointsHandler).Assembly, Layers.Infrastructure);
    [Fact] public void The_domain_takes_the_time_as_a_parameter() => Layers.DomainShouldNotReadTheClock(typeof(Account).Assembly);
    [Fact] public void Every_error_has_a_valid_and_unique_code() => ErrorCatalog.ShouldBeValid(typeof(Account).Assembly, typeof(TransferPointsHandler).Assembly);
    [Fact] public void Every_error_is_named_by_a_test() => ErrorCatalog.ShouldBeCovered(typeof(ArchitectureTests).Assembly, typeof(Account).Assembly, typeof(TransferPointsHandler).Assembly);
    [Fact] public void Every_error_reaches_clients_in_its_fullest_form() => ErrorCatalog.EnrichmentShouldBeComplete(typeof(Account).Assembly, typeof(TransferPointsHandler).Assembly);
    [Fact] public void No_result_looks_like_the_envelope() => ResultShapes.ShouldNotLookLikeTheEnvelope(typeof(TransferPointsHandler).Assembly);
    [Fact] public void The_domain_map_is_up_to_date() => DomainMap.ShouldBeUpToDate("../docs/domain-map.md", [typeof(Account).Assembly, typeof(TransferPointsHandler).Assembly]);
}
