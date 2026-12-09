using AwesomeAssertions;
using Microsoft.CodeAnalysis;

namespace Koto.Analyzers.Tests;

/// <summary>KOTO001 — a result that nobody looks at hides a refusal.</summary>
public class DiscardedResultTests
{
    [Fact]
    public async Task A_domain_operation_called_as_a_statement_is_reported()
    {
        var found = await Analyzed.Members("""
            public void Handle(Order order)
            {
                order.Cancel();
            }
            """);

        var diagnostic = found.Should().ContainSingle().Subject;
        diagnostic.Id.Should().Be("KOTO001");
        diagnostic.Code.Should().Be("order.Cancel()");
        diagnostic.Severity.Should().Be(DiagnosticSeverity.Error);
        diagnostic.Message.Should().Be(
            "The result of 'Cancel' is discarded, so a refusal would go unnoticed. " +
            "Return it, check it, or write '_ = …' to discard it on purpose.");
    }

    [Fact]
    public async Task A_result_with_a_value_is_reported_too()
    {
        var found = await Analyzed.Members("public void Handle(Order order) { order.Count(); }");

        found.Should().ContainSingle().Which.Code.Should().Be("order.Count()");
    }

    [Fact]
    public async Task An_awaited_handler_call_is_reported()
    {
        var found = await Analyzed.Members("""
            public async Task Handle(IOrders orders, Order order)
            {
                await orders.CancelAsync(order);
                await orders.CountAsync();
            }
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO001", "await orders.CancelAsync(order)"),
            ("KOTO001", "await orders.CountAsync()"));
        found[0].Message.Should().StartWith("The result of 'CancelAsync' is discarded");
    }

    [Fact]
    public async Task ConfigureAwait_does_not_hide_the_call()
    {
        var found = await Analyzed.Members("""
            public async Task Handle(IOrders orders, Order order)
            {
                await orders.CancelAsync(order).ConfigureAwait(false);
                await orders.CheckAsync().ConfigureAwait(false);
            }
            """);

        found.Should().HaveCount(2);
        found[0].Message.Should().StartWith("The result of 'CancelAsync' is discarded");
        found[1].Message.Should().StartWith("The result of 'CheckAsync' is discarded");
    }

    [Fact]
    public async Task A_call_that_is_not_even_awaited_is_reported()
    {
        var found = await Analyzed.Members("public void Handle(IOrders orders, Order order) { orders.CancelAsync(order); }");

        found.Should().ContainSingle().Which.Code.Should().Be("orders.CancelAsync(order)");
    }

    [Fact]
    public async Task A_call_through_a_null_conditional_is_reported()
    {
        var found = await Analyzed.Members("""
            public void Handle(Order? order, IOrders? orders)
            {
                order?.Cancel();
                orders?.CancelAsync(order!);
            }
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO001", "order?.Cancel()"),
            ("KOTO001", "orders?.CancelAsync(order!)"));
        found[0].Message.Should().StartWith("The result of 'Cancel' is discarded");
    }

    [Fact]
    public async Task ConfigureAwait_on_a_call_that_is_not_awaited_is_reported()
    {
        var found = await Analyzed.Members("""
            public void Handle(IOrders orders, Order order)
            {
                orders.CancelAsync(order).ConfigureAwait(false);
            }
            """);

        found.Should().ContainSingle().Which.Message.Should().StartWith("The result of 'CancelAsync' is discarded");
    }

    [Fact]
    public async Task A_result_stored_in_a_variable_nobody_reads_is_reported()
    {
        var found = await Analyzed.Members("""
            public async Task<Result> Handle(IOrders orders, Order order)
            {
                var cancelled = order.Cancel();
                var counted = await orders.CountAsync();
                return Result.Ok;
            }
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO001", "cancelled = order.Cancel()"),
            ("KOTO001", "counted = await orders.CountAsync()"));
        found[0].Message.Should().Be(
            "The result of 'Cancel' is stored in 'cancelled', but nothing reads it, so a refusal would go unnoticed. " +
            "Return it, check it, or write '_ = …' to discard it on purpose.");
    }

    [Fact]
    public async Task A_variable_that_is_read_later_or_somewhere_else_is_fine()
    {
        var found = await Analyzed.Members("""
            public Result Returned(Order order)
            {
                var cancelled = order.Cancel();
                return cancelled;
            }

            public Func<bool> Captured(Order order)
            {
                var counted = order.Count();
                return () => counted.IsSuccess;
            }

            public bool Overwritten(Order order)
            {
                var result = order.Cancel();
                result = order.Cancel();
                return result.IsSuccess;
            }

            public Result NotFromACall()
            {
                var ok = Result.Ok;
                return Result.Ok;
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_lambda_that_drops_the_result_is_reported()
    {
        var found = await Analyzed.Members("public void Handle(List<Order> orders) { orders.ForEach(order => order.Cancel()); }");

        found.Should().ContainSingle().Which.Code.Should().Be("order.Cancel()");
    }

    [Fact]
    public async Task A_combined_result_is_a_result()
    {
        var found = await Analyzed.Members("public void Handle(Order a, Order b) { Result.Combine(a.Cancel(), b.Cancel()); }");

        found.Should().ContainSingle().Which.Code.Should().Be("Result.Combine(a.Cancel(), b.Cancel())");
    }

    [Fact]
    public async Task A_result_that_is_returned_stored_checked_or_asserted_is_fine()
    {
        var found = await Analyzed.Members("""
            public Result Returned(Order order) => order.Cancel();

            public Result ReturnedFromABlock(Order order)
            {
                return order.Cancel();
            }

            public bool Checked(Order order)
            {
                if (order.Cancel().IsFailure) return false;
                var count = order.Count();
                return count.IsSuccess;
            }

            public string Matched(Order order) => order.Cancel().Match(() => "ok", errors => "failed");

            public async Task<AppResult> Awaited(IOrders orders, Order order) => await orders.CancelAsync(order);

            public void NotAResult(Order order)
            {
                order.Touch();
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_discard_says_it_was_dropped_on_purpose()
    {
        var found = await Analyzed.Members("""
            public async Task Handle(IOrders orders, Order order)
            {
                _ = order.Cancel();
                _ = await orders.CancelAsync(order);
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task Verifying_a_call_on_a_substitute_is_not_a_dropped_result()
    {
        var found = await Analyzed.Members("""
            public async Task Verify(IOrders orders, Order order)
            {
                await orders.Received(1).CancelAsync(order);
                await orders.DidNotReceive().CountAsync();
                orders.CancelAsync(order).Returns(AppResult.Ok);
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task Code_that_does_not_use_Koto_is_left_alone()
    {
        var found = await Analyzed.Source(
            "public class Sample { public int Count() => 1; public void Handle() { Count(); } }",
            withKoto: false);

        found.Should().BeEmpty();
    }
}
