using AwesomeAssertions;
using Koto.Testing.Catalog;
using SignIns;

namespace Koto.Testing.Tests;

/// <summary>
/// Owner's decision A1 of round 4: a command with an outcome shows its outcomes, and what the endpoint answers — the
/// refusal of its check and of its answer to an outcome — is an answer of the use case, from <c>endpoint</c>.
/// </summary>
public class DomainMapOutcomesTests
{
    private static readonly string Map = DomainMap.Describe(typeof(Account).Assembly);

    private static string Section(string heading)
    {
        var start = Map.IndexOf(heading + "\n", StringComparison.Ordinal);
        start.Should().BeGreaterThanOrEqualTo(0, $"the map has {heading}");
        var end = Map.IndexOf("\n### ", start + heading.Length, StringComparison.Ordinal);
        return end < 0 ? Map[start..] : Map[start..(end + 1)];
    }

    [Fact]
    public void A_command_with_an_outcome_lists_its_outcomes_and_the_answers_of_its_endpoint()
    {
        Section("### SignInCommand").Should().Be("""
            ### SignInCommand

            `SignInCommand(Guid Account, string Password)` → `SignInOutcome` — Signs in with a password.

            Calls `Account.SignIn`.

            Outcomes: `SignedIn`, `WrongPassword`.

            | Answer | HTTP | Field | Error | From |
            |---|---|---|---|---|
            | `general.value.is-required` | 400 | `account`, `password` | `ValueIsRequired` | binding |
            | `signins.sign-in.rate-limited` | 429 |  | `TooManySignInAttempts` | endpoint |
            | `signins.account.not-found` | 404 |  | `AccountNotFound` | handler |
            | `signins.account.locked` | 422 |  | `AccountIsLocked` | `Account.SignIn` |
            | `signins.credentials.wrong` | 422 |  | `WrongCredentials` | endpoint |

            """);
    }

    [Fact]
    public void The_answer_of_a_minimal_api_route_written_as_a_method_is_read_too()
    {
        Section("### SignInAtKioskCommand").Should().Contain("""
            | `signins.credentials.wrong` | 422 |  | `WrongCredentials` | endpoint |
            """);
    }

    [Fact]
    public void An_outcome_is_neither_a_service_nor_a_fact_of_the_domain()
    {
        Map.Should().NotContain("### SignedIn").And.NotContain("### WrongPassword");
    }
}
