// A fake partner loyalty programme in its own process: the worker is killed with -9, the partner keeps its memory.
//   POST /credits, /credits/cancel, /holds, /holds/release   the contract, by the Idempotency-Key header
//   POST /members, POST /faults, GET /state                  for the scenario: enrol a member, break the partner, read it
using Bonus.Partner;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddSingleton<Programme>();
var app = builder.Build();
var partner = app.Services.GetRequiredService<Programme>();

// Down: the connection is dropped before anything is done, as if the process were gone. The scenario's endpoints stay up.
app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    if (partner.Down && (path.StartsWithSegments("/credits") || path.StartsWithSegments("/holds")))
        context.Abort();
    else
        await next();
});

app.MapPost("/credits", (HttpRequest http, CreditRequest body) => Keyed(http, key => partner.Credit(key, body.Member, body.Points, body.Reward)));
app.MapPost("/credits/cancel", (HttpRequest http) => Keyed(http, partner.CancelCredit));
app.MapPost("/holds", (HttpRequest http, HoldRequest body) => Keyed(http, key => partner.Hold(key, body.Member, body.Points)));
app.MapPost("/holds/release", (HttpRequest http) => Keyed(http, partner.ReleaseHold));

app.MapPost("/members", (Member member) => partner.Enroll(member.Id, member.Points));
app.MapPost("/faults", (Faults faults) =>
{
    partner.FailBefore = faults.FailBefore;
    partner.LoseAnswer = faults.LoseAnswer;
    partner.Down = faults.Down;
    partner.MembersSpendAtOnce = faults.MembersSpendAtOnce;
});
app.MapGet("/state", partner.Read);

app.Run();

static IResult Keyed(HttpRequest http, Func<string, Answer> call)
{
    var key = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrEmpty(key)) return Results.BadRequest();   // a call without a key is never applied

    var answer = call(key);
    return answer.Body is null ? Results.StatusCode(answer.Status) : Results.Json(answer.Body, statusCode: answer.Status);
}

sealed record CreditRequest(Guid Member, int Points, string Reward);
sealed record HoldRequest(Guid Member, int Points);
sealed record Member(Guid Id, int Points);
sealed record Faults(double FailBefore = 0, double LoseAnswer = 0, bool Down = false, bool MembersSpendAtOnce = false);
