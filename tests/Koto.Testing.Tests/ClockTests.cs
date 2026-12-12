using AwesomeAssertions;
using ClockDomain;
using Koto.Testing.Architecture;
using PureDomain.Accounts;

namespace Koto.Testing.Tests;

/// <summary>The domain takes the time (and anything random) as a parameter; one test proves it does not read it itself.</summary>
public class ClockTests
{
    [Fact]
    public void Every_read_of_the_clock_and_every_made_up_GUID_is_listed_with_its_place()
    {
        var check = () => Layers.DomainShouldNotReadTheClock(typeof(Ticket).Assembly);

        var message = check.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().Contain("ClockDomain.Ticket.OpenNow reads DateTimeOffset.UtcNow");
        message.Should().Contain("ClockDomain.Ticket.NewCorrelation reads Guid.NewGuid");
        message.Should().Contain("ClockDomain.Ticket.Later reads DateTime.Now");
        message.Should().Contain("ClockDomain.Ticket.AskAsync reads TimeProvider.System");
        message.Should().Contain("ClockDomain.Calendar.Today reads DateTime.Today");
        message.Should().Contain("DateTimeOffset now");
    }

    [Fact]
    public void Taking_the_time_as_a_parameter_and_minting_ids_in_an_id_type_is_fine()
    {
        var check = () => Layers.DomainShouldNotReadTheClock(typeof(Ticket).Assembly);

        var message = check.Should().Throw<InvalidOperationException>().Which.Message;
        message.Should().NotContain("Ticket.Open ").And.NotContain("Ticket.IsOverdue").And.NotContain("TicketId");
    }

    [Fact]
    public void An_event_makes_its_own_identity_and_reads_no_clock()
    {
        // PureDomain raises events; DomainEvent creates its EventId on first read. That is where an event's identity
        // is made, like OrderId.New() for an order — not a value the model should have been given.
        var check = () => Layers.DomainShouldNotReadTheClock(typeof(Account).Assembly);

        check.Should().NotThrow();
    }

    [Fact]
    public void A_reader_named_on_purpose_is_allowed()
    {
        var check = () => Layers.DomainShouldNotReadTheClock(typeof(Ticket).Assembly, "ClockDomain.Ticket", "ClockDomain.Calendar");

        check.Should().NotThrow();
    }

    [Fact]
    public void An_exception_is_named_by_the_full_name_of_the_type_that_reads()
    {
        var check = () => Layers.DomainShouldNotReadTheClock(typeof(Ticket).Assembly, "ClockDomain.Calendar");

        check.Should().Throw<InvalidOperationException>().Which.Message.Should().NotContain("Calendar.Today");
    }
}
