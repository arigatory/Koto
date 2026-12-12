using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

namespace Koto.Tests.Shared;

/// <summary>
/// xUnit with one difference: when the container of the assembly did not start, one of its Docker tests (marked
/// <c>[Trait("Category", "Integration")]</c>) fails with the reason and the others are skipped, instead of each of them
/// failing with the same stack. The run stays red, whatever filter selected the tests. xUnit 2 cannot skip a test while
/// running it, hence a framework of our own; the project turns it on with the <c>Xunit.TestFramework</c> attribute.
/// </summary>
internal sealed class DockerTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    private sealed class Executor(AssemblyName assemblyName, ISourceInformationProvider sources, IMessageSink diagnostics)
        : XunitTestFrameworkExecutor(assemblyName, sources, diagnostics)
    {
        protected override void RunTestCases(
            IEnumerable<IXunitTestCase> testCases, IMessageSink executionMessageSink, ITestFrameworkExecutionOptions executionOptions) =>
            base.RunTestCases(testCases.Select(Guard), executionMessageSink, executionOptions);

        private static IXunitTestCase Guard(IXunitTestCase testCase) =>
            testCase.Traits.TryGetValue("Category", out var categories) && categories.Contains("Integration")
                ? new DockerTestCase(testCase)
                : testCase;
    }
}

/// <summary>A test that needs the container: it runs only if the container started.</summary>
internal sealed partial class DockerTestCase : LongLivedMarshalByRefObject, IXunitTestCase
{
    private static int _reported;
    private IXunitTestCase test;

    public DockerTestCase(IXunitTestCase test) => this.test = test;

    /// <summary>For the serializer of xUnit.</summary>
    public DockerTestCase() => test = null!;

    // Implemented by the assembly whose container is shared (TestPostgres): its start is awaited before the test runs,
    // so that tests starting side by side do not fail one by one. A container of a class fixture (Kafka) has started or
    // given up before the first test of the class.
    static partial void StartSharedContainer(ref Task? start);

    public async Task<RunSummary> RunAsync(
        IMessageSink diagnosticMessageSink, IMessageBus messageBus, object[] constructorArguments,
        ExceptionAggregator aggregator, CancellationTokenSource cancellationTokenSource)
    {
        Task? start = null;
        StartSharedContainer(ref start);
        if (start is not null)
            await Task.WhenAny(start); // its failure is in ContainerStart.Failure

        return ContainerStart.Failure is { } failure
            ? Report(messageBus, failure)
            : await test.RunAsync(diagnosticMessageSink, messageBus, constructorArguments, aggregator, cancellationTokenSource);
    }

    private RunSummary Report(IMessageBus bus, ContainerStartException failure)
    {
        var fails = Interlocked.Exchange(ref _reported, 1) == 0;
        var result = new XunitTest(this, DisplayName);
        bus.QueueMessage(new TestCaseStarting(this));
        bus.QueueMessage(new TestStarting(result));
        bus.QueueMessage(fails
            ? new TestFailed(result, 0, null, new ContainerStartException(
                failure.Message + "\nThis one test reports it for the assembly; its other Docker tests are skipped.",
                failure.InnerException!))
            : new TestSkipped(result, "Not run: the container did not start, see the one failed test of this assembly."));
        bus.QueueMessage(new TestFinished(result, 0, null));
        var summary = new RunSummary { Total = 1, Failed = fails ? 1 : 0, Skipped = fails ? 0 : 1 };
        bus.QueueMessage(new TestCaseFinished(this, 0, summary.Total, summary.Failed, summary.Skipped));
        return summary;
    }

    public IMethodInfo Method => test.Method;
    public string DisplayName => test.DisplayName;
    public string SkipReason => test.SkipReason;
    public ISourceInformation SourceInformation { get => test.SourceInformation; set => test.SourceInformation = value; }
    public ITestMethod TestMethod => test.TestMethod;
    public object[] TestMethodArguments => test.TestMethodArguments;
    public Dictionary<string, List<string>> Traits => test.Traits;
    public string UniqueID => test.UniqueID;
    public int Timeout => test.Timeout;
    public Exception InitializationException => test.InitializationException;
    public void Serialize(IXunitSerializationInfo info) => info.AddValue("test", test);
    public void Deserialize(IXunitSerializationInfo info) => test = info.GetValue<IXunitTestCase>("test");
}
