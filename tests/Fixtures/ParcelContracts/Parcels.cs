using Koto.Application;

namespace ParcelContracts;

/// <summary>Has an aggregate: its events go out keyed by the parcel, so one parcel's events keep their order.</summary>
public sealed record ParcelShipped : IntegrationEvent
{
    public const string Topic = "tests.parcel-shipped";

    public Guid ParcelId { get; init; }

    protected override string? PartitionKey => ParcelId.ToString();
}

/// <summary>No partition key: goes out without a Kafka key.</summary>
public sealed record ParcelLost : IntegrationEvent
{
    public const string Topic = "tests.parcel-lost";
}

/// <summary>A query declared in a contracts project that <c>AddKotoApplication</c> does not scan.</summary>
public sealed record ParcelWeightQuery : IQuery<int>;
