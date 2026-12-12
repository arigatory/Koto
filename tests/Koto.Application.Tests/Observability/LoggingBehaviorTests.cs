using AwesomeAssertions;
using Microsoft.Extensions.Logging;

namespace Koto.Application.Tests.Observability;

public sealed class LoggingBehaviorTests
{
    private sealed record PackBox : ICommand;

    internal sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Add((logLevel, formatter(state, exception)));
    }

    [Fact]
    public async Task A_successful_request_is_logged_only_at_debug()
    {
        var logger = new RecordingLogger<LoggingBehavior<PackBox, AppResult>>();
        var behavior = new LoggingBehavior<PackBox, AppResult>(logger);

        _ = await behavior.HandleAsync(new PackBox(), () => Task.FromResult(AppResult.Ok), default);

        logger.Entries.Should().NotBeEmpty().And.OnlyContain(e => e.Level == LogLevel.Debug);
    }

    [Fact]
    public async Task A_failed_result_is_one_information_line_with_the_first_code()
    {
        var logger = new RecordingLogger<LoggingBehavior<PackBox, AppResult>>();
        var behavior = new LoggingBehavior<PackBox, AppResult>(logger);

        _ = await behavior.HandleAsync(new PackBox(),
            () => Task.FromResult((AppResult)new TestError("boxes.box.too-big", "Too big")), default);

        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Information)
            .Which.Message.Should().Contain("boxes.box.too-big").And.Contain(nameof(PackBox));
        logger.Entries.Where(e => e.Level != LogLevel.Information).Should().OnlyContain(e => e.Level == LogLevel.Debug);
    }

    [Fact]
    public async Task An_exception_is_an_error()
    {
        var logger = new RecordingLogger<LoggingBehavior<PackBox, AppResult>>();
        var behavior = new LoggingBehavior<PackBox, AppResult>(logger);

        var act = () => behavior.HandleAsync(new PackBox(), () => throw new InvalidOperationException("boom"), default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        logger.Entries.Should().ContainSingle(e => e.Level == LogLevel.Error);
    }
}
