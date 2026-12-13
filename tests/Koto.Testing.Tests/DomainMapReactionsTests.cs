using AwesomeAssertions;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;
using Koto.Testing.Catalog;
using Points.Application;
using Points.Domain;

namespace Koto.Testing.Tests;

/// <summary>
/// ADR-040: a command's domain events are handled in its transaction. The map follows the chain — the command, the
/// events it raises, their handlers, what those change, refuse and publish, which read models they ask to refresh
/// (ADR-045) — and lays the handlers' refusals at the command's door, because they are the command's answers.
/// </summary>
public class DomainMapReactionsTests
{
    private static readonly string Map = DomainMap.Describe(typeof(Account).Assembly);

    [Fact]
    public void A_command_shows_what_its_events_set_off_in_the_same_transaction()
    {
        Section("### SendPointsCommand").Should().StartWith("""
            ### SendPointsCommand

            `SendPointsCommand(Guid From, Guid To, int Points)` — Moves points between two accounts.

            Calls `Account.Send`. Raises `PointsSent`.

            In the same transaction:

            - `PointsSent` → `AnnounceTheTransfer`: publishes `PointsTransferredV1`
            - `PointsSent` → `CreditTheRecipient`: changes `Account` (`Account.Receive`); raises `PointsReceived`
              - `PointsReceived` → `RecordTheReceipt`: changes `Ledger` (`Ledger.Record`); raises `ReceiptRecorded`
                - `ReceiptRecorded` → `TopUpOnReceipt`: changes `Account` (`Account.Receive`); raises `PointsReceived` (a loop: the commit stops it)
            - `PointsSent` → `AddToTheStatement`: refreshes `StatementProjection`

            """);
    }

    [Fact]
    public void The_refusals_of_the_handlers_are_answers_of_the_command()
    {
        Section("### SendPointsCommand").Should().EndWith("""
            | Answer | HTTP | Field | Error | From |
            |---|---|---|---|---|
            | `general.value.is-required` | 400 | `from`, `to`, `points` | `ValueIsRequired` | binding |
            | `points.account.not-found` | 404 |  | `AccountNotFound` | handler |
            | `points.account.daily-limit-reached` | 422 |  | `DailyLimitReached` | `Account.Send` |
            | `points.account.not-enough-points` | 422 |  | `NotEnoughPoints` | `Account.Send` |
            | `points.account.frozen` | 422 |  | `AccountIsFrozen` | `Account.Receive` |

            """);
    }

    [Fact]
    public void An_event_names_its_handlers()
    {
        Map.Should().Contain("""
            - `PointsSent(AccountId From, AccountId To, int Points)`
              - handled by `AnnounceTheTransfer`, `CreditTheRecipient`, `AddToTheStatement`
            - `ReceiptRecorded(AccountId Account)`
              - handled by `TopUpOnReceipt`
            """);
    }

    [Fact]
    public void Facts_show_the_data_they_are_built_from_and_their_conditions_and_a_factory_of_errors_is_no_service()
    {
        // probe3-a Н3: `Money(decimal Rubles, bool IsZero)` was read from the properties, a fact without methods
        // was missing; review3-core Н-9: a static factory of errors was listed as a service.
        Section("## Domain services and facts").Should().Be("""
            ## Domain services and facts

            - `Bonus` — Points as an amount.
              - `IsNone` → `bool` — No points at all.
              - `Of(int points)` → `Bonus`
            - `TransferLimit(int PerDay, int SentToday)` — What the bank knows about the sender today: a fact from outside the account.
              - `UsualPerDay` = 10 — How many transfers a day allows when the bank says nothing else.
              - `IsReached` → `bool` — The sender has sent as many transfers today as a day allows.

            """);
    }

    [Fact]
    public void An_entity_inside_an_aggregate_has_its_rules_on_the_map()
    {
        // probe3-a Н3: the rule of an entity (`Loan.DaysOverdue`) was nowhere on the map.
        Section("## Entities").Should().Be("""
            ## Entities

            - `Receipt` (inside `Ledger`) — One line of the statement.
              - `LargeFrom` = 100 — From this many points a receipt is large.
              - `IsEmpty` → `bool` — A receipt of nothing, kept for the record.
              - `IsLarge(int threshold)` → `bool` — A receipt the statement shows in bold.

            """);
    }

    [Fact]
    public void The_handlers_of_an_event_are_listed_in_the_order_they_run()
    {
        // review4-core Н4-2: the map sorted by the short name, the handlers run in the order of their full names.
        var services = new ServiceCollection().AddKotoApplication(typeof(SendPointsHandler).Assembly);
        var running = services.Where(service => service.ServiceType == typeof(IDomainEventHandler<PointsSent>))
            .Select(service => $"`{service.ImplementationType!.Name}`");

        Map.Should().Contain($"- handled by {string.Join(", ", running)}\n");
    }

    [Fact]
    public void A_handler_of_the_base_event_is_not_shown_at_any_event_because_it_never_runs()
    {
        // review4-core Н4-1: Koto resolves the handlers of an event's own type; IDomainEventHandler<DomainEvent> is not one.
        Map.Should().NotContain(nameof(AuditEveryEvent));
    }

    private static string Section(string heading)
    {
        var start = Map.IndexOf(heading + "\n", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"the map should have a section '{heading}'");
        var end = Map.IndexOf("\n#", start + heading.Length, StringComparison.Ordinal);
        return end < 0 ? Map[start..] : Map[start..(end + 1)][..^1];
    }
}
