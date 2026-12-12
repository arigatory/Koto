using Koto.Application;

namespace ForgottenContracts;

/// <summary>An integration event of a contracts assembly that no route of the service covers.</summary>
public sealed record ReceiptIssuedV1 : IntegrationEvent
{
    public const string Topic = "billing.receipt-issued";

    public string Label { get; init; } = "";
}
