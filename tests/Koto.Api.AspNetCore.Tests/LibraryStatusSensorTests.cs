using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Koto.Api.AspNetCore.Tests;

/// <summary>
/// Sensor for owner decision 3c of round 4: every code the library sends by itself leaves with the status the
/// classifier (<see cref="ErrorHttpStatus"/>) gives that code — so the domain map, a client's retry policy and an
/// alert read the same status the response carries. The answers are not listed here: the test asks the library for
/// every status 400–599 and for each exception it answers, and it finds the library's errors by reflection.
/// </summary>
public class LibraryStatusSensorTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    // Codes whose status is the answer's, not the code's (owner decision C10): RequestRefused carries it in
    // details.status (406, 408, 413…), and so does ServerFailed (501, 502, 504… an endpoint answered without a body).
    // The classifier gives them the class: 400 and 500.
    private static readonly HashSet<string> StatusInDetails = ["general.request.refused", "general.server.failed"];

    private static readonly int[] Statuses = Enumerable.Range(400, 200)
        .Where(status => status != KotoExceptionResponse.ClientClosedRequest)
        .ToArray();

    private static async Task<IHost> StartAsync() =>
        await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureServices(services =>
                {
                    services.AddRouting();
                    services.AddKotoAspNetCore();
                })
                .Configure(app =>
                {
                    app.UseKotoErrorResponses();
                    app.UseRouting();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapGet("/status/{status:int}", (int status) => Results.StatusCode(status));
                        endpoints.MapGet("/throw", IResult () => throw new InvalidOperationException("boom"));
                        endpoints.MapGet("/too-large", IResult () =>
                            throw new BadHttpRequestException("Request body too large.", StatusCodes.Status413PayloadTooLarge));
                        endpoints.MapGet("/unreadable", IResult () => throw new BadHttpRequestException("Unreadable."));
                        endpoints.MapPost("/body", (RenameThing command) => command.Name);
                    });
                }))
            .StartAsync();

    private sealed record Sent(int Status, string Code, IReadOnlyDictionary<string, object?> Details);

    // Everything the library answers by itself in this host: a bodiless answer of every status, an unexpected
    // exception, an unreadable request of two statuses, a body that does not bind.
    private static async Task<IReadOnlyList<Sent>> EverythingSentAsync()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var responses = new List<HttpResponseMessage>();
        foreach (var status in Statuses)
            responses.Add(await client.GetAsync($"/status/{status}"));
        responses.Add(await client.GetAsync("/throw"));
        responses.Add(await client.GetAsync("/too-large"));
        responses.Add(await client.GetAsync("/unreadable"));
        responses.Add(await client.PostAsync("/body", new StringContent("{}", System.Text.Encoding.UTF8, "application/json")));
        responses.Add(await client.PostAsync("/body", new StringContent("{", System.Text.Encoding.UTF8, "application/json")));
        responses.Add(await client.DeleteAsync("/body"));

        var sent = new List<Sent>();
        foreach (var response in responses)
        {
            var envelope = JsonSerializer.Deserialize<Envelope<object?>>(await response.Content.ReadAsStringAsync(), Web)!;
            foreach (var error in envelope.Errors)
                sent.Add(new Sent((int)response.StatusCode, error.Code, error.Details));
        }

        return sent;
    }

    [Fact]
    public async Task Every_code_the_library_sends_by_itself_leaves_with_the_status_of_its_code()
    {
        var sent = await EverythingSentAsync();

        sent.Should().HaveCountGreaterThanOrEqualTo(Statuses.Length);
        sent.Should().Contain(answer => answer.Code == "general.server.failed" && answer.Status == 501);
        foreach (var answer in sent)
        {
            if (StatusInDetails.Contains(answer.Code))
            {
                answer.Details["status"]!.ToString().Should().Be(answer.Status.ToString(System.Globalization.CultureInfo.InvariantCulture));
                (ErrorHttpStatus.Of(answer.Code) / 100).Should().Be(answer.Status / 100, $"{answer.Code} is sent with {answer.Status}");
                continue;
            }

            ErrorHttpStatus.Of(answer.Code).Should().Be(answer.Status, $"{answer.Code} is sent with {answer.Status}");
        }
    }

    [Fact]
    public async Task Every_error_the_api_package_defines_is_one_it_sends()
    {
        var sent = (await EverythingSentAsync()).Select(answer => answer.Code).ToHashSet();
        var defined = ErrorTypes(typeof(KotoApiOptions).Assembly).Select(CodeOf).ToArray();

        defined.Should().NotBeEmpty();
        sent.Should().Contain(defined, "an error the package defines but this sensor never sees could leave with any status");
    }

    // The library's own codes are requests not understood, conflicts, or answers of the infrastructure: none of them
    // may fall into the class of a domain's refusal (422), which is the service's to fill.
    [Fact]
    public void No_code_the_library_defines_falls_into_the_class_of_a_domains_refusal()
    {
        var assemblies = new[] { typeof(Error).Assembly, typeof(ErrorHttpStatus).Assembly, typeof(KotoApiOptions).Assembly };

        var codes = assemblies.SelectMany(ErrorTypes).Select(CodeOf).ToArray();

        codes.Should().Contain(["general.value.is-required", "general.aggregate.conflict", "general.server.internal-error"]);
        codes.Should().AllSatisfy(code => ErrorHttpStatus.Of(code).Should().NotBe(ErrorHttpStatus.RuleViolation, code));
    }

    // An EnrichedError wraps another error and has no code of its own.
    private static IEnumerable<Type> ErrorTypes(Assembly assembly) =>
        assembly.GetExportedTypes().Where(type => typeof(Error).IsAssignableFrom(type) && !type.IsAbstract
            && !typeof(EnrichedError).IsAssignableFrom(type));

    // A library error's code does not depend on its data: any arguments will do.
    private static string CodeOf(Type type)
    {
        var constructor = type.GetConstructors().OrderBy(c => c.GetParameters().Length).First();
        var arguments = constructor.GetParameters()
            .Select(p => p.ParameterType == typeof(string) ? "x" : p.ParameterType.IsValueType ? Activator.CreateInstance(p.ParameterType) : null)
            .ToArray();
        return ((Error)constructor.Invoke(arguments)).Code;
    }
}
