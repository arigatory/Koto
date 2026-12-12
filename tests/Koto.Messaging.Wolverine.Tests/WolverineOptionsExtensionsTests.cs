using AwesomeAssertions;
using Wolverine;

namespace Koto.Messaging.Wolverine.Tests;

public sealed class WolverineOptionsExtensionsTests
{
    public sealed record GoodEvent(Guid Id) : Koto.Application.IntegrationEvent
    {
        public const string Topic = "tests.good-event";
    }

    // Wolverine 6 adds a converter to the options it is given and freezes them on first use; a second
    // endpoint or a second host in the same process then failed with "JsonSerializerOptions is read-only".
    [Fact]
    public void Every_endpoint_gets_its_own_contract_json_settings()
    {
        var first = WolverineOptionsExtensions.ContractJson();
        first.MakeReadOnly(populateMissingResolver: true);

        var second = WolverineOptionsExtensions.ContractJson();

        second.Should().NotBeSameAs(first);
        second.IsReadOnly.Should().BeFalse();
        second.PropertyNamingPolicy.Should().Be(System.Text.Json.JsonNamingPolicy.CamelCase);
    }

    [Fact]
    public void PublishIntegrationEvents_routes_events_with_topic_constant()
    {
        var options = new WolverineOptions();
        options.UseKotoKafka("localhost:9092", "tests", partitions: 1);

        var act = () => options.PublishIntegrationEvents(typeof(GoodEvent).Assembly);

        // В этой же сборке ниже есть BadEvent без Topic — конвенция обязана упасть fail-fast.
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Topic*");
    }

    [Fact]
    public void UseKotoKafka_registers_default_consumer_retry_policy()
    {
        var options = new WolverineOptions();

        options.UseKotoKafka("localhost:9092", "tests", partitions: 1);

        // Без политики Wolverine после первого исключения уводит сообщение в dead letter —
        // гонки топиков («предпосылка ещё не обработана») теряли бы события навсегда.
        options.Policies.Failures.Should().NotBeEmpty();
    }

    [Fact]
    public void UseKotoKafka_rejects_empty_connection_string()
    {
        var options = new WolverineOptions();

        var act = () => options.UseKotoKafka("  ", "tests", partitions: 1);

        act.Should().Throw<ArgumentException>();
    }

    public sealed record BadEvent(Guid Id) : Koto.Application.IntegrationEvent;

    [Fact]
    public void UseKotoKafka_requires_at_least_one_partition()
    {
        var options = new WolverineOptions();

        var act = () => options.UseKotoKafka("localhost:9092", "tests", partitions: 0);

        act.Should().Throw<ArgumentOutOfRangeException>();
    }
}
