// A fake partner loyalty programme: credits points once per Idempotency-Key, cancels what a key holds.
// Sometimes answers 503 without doing anything, sometimes does the work and answers 503 (the answer is lost).
using Npgsql;

var conn = Environment.GetEnvironmentVariable("PARTNER_DB") ?? "Host=localhost;Port=55611;Database=partner;Username=postgres;Password=pg";
var failBefore = double.Parse(Environment.GetEnvironmentVariable("PARTNER_FAIL_BEFORE") ?? "0.15", System.Globalization.CultureInfo.InvariantCulture);
var failAfter = double.Parse(Environment.GetEnvironmentVariable("PARTNER_FAIL_AFTER") ?? "0.05", System.Globalization.CultureInfo.InvariantCulture);

await using (var admin = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(conn) { Database = "postgres" }.ConnectionString))
{
    await admin.OpenAsync();
    var exists = await new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = 'partner'", admin).ExecuteScalarAsync();
    if (exists is null) await new NpgsqlCommand("CREATE DATABASE partner", admin).ExecuteNonQueryAsync();
}
var data = NpgsqlDataSource.Create(conn);
await using (var c = data.CreateCommand("""
    CREATE TABLE IF NOT EXISTS credits (
        key text PRIMARY KEY, account uuid, points int NOT NULL DEFAULT 0,
        status text NOT NULL, requests int NOT NULL DEFAULT 1, reversed_points int NOT NULL DEFAULT 0,
        created_at timestamptz NOT NULL DEFAULT now());
    CREATE TABLE IF NOT EXISTS requests (id bigserial PRIMARY KEY, key text, kind text, answer int, at timestamptz DEFAULT now());
    """)) await c.ExecuteNonQueryAsync();

var app = WebApplication.CreateBuilder(args).Build();

async Task Log(string? key, string kind, int answer)
{
    await using var c = data.CreateCommand("INSERT INTO requests(key, kind, answer) VALUES ($1, $2, $3)");
    c.Parameters.AddWithValue((object?)key ?? DBNull.Value); c.Parameters.AddWithValue(kind); c.Parameters.AddWithValue(answer);
    await c.ExecuteNonQueryAsync();
}

app.MapPost("/credits", async (HttpRequest http, CreditRequest body) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    if (string.IsNullOrEmpty(key)) { await Log(null, "credit", 400); return Results.BadRequest(); }
    if (Random.Shared.NextDouble() < failBefore) { await Log(key, "credit", 503); return Results.StatusCode(503); }

    await using var c = data.CreateCommand("""
        INSERT INTO credits(key, account, points, status) VALUES ($1, $2, $3, 'credited')
        ON CONFLICT (key) DO UPDATE SET requests = credits.requests + 1
        RETURNING status
        """);
    c.Parameters.AddWithValue(key); c.Parameters.AddWithValue(body.AccountId); c.Parameters.AddWithValue(body.Points);
    var status = (string)(await c.ExecuteScalarAsync())!;
    if (status == "cancelled") { await Log(key, "credit", 409); return Results.Conflict(new { reason = "cancelled" }); }
    if (Random.Shared.NextDouble() < failAfter) { await Log(key, "credit-lost-answer", 503); return Results.StatusCode(503); }
    await Log(key, "credit", 200);
    return Results.Ok(new { creditId = Guid.NewGuid() });
});

app.MapPost("/credits/cancel", async (HttpRequest http) =>
{
    var key = http.Headers["Idempotency-Key"].ToString();
    if (Random.Shared.NextDouble() < failBefore) { await Log(key, "cancel", 503); return Results.StatusCode(503); }
    await using var c = data.CreateCommand("""
        INSERT INTO credits(key, status) VALUES ($1, 'cancelled')
        ON CONFLICT (key) DO UPDATE SET
            reversed_points = CASE WHEN credits.status = 'credited' THEN credits.points ELSE credits.reversed_points END,
            status = 'cancelled', requests = credits.requests + 1
        """);
    c.Parameters.AddWithValue(key);
    await c.ExecuteNonQueryAsync();
    await Log(key, "cancel", 204);
    return Results.NoContent();
});

app.Run();

record CreditRequest(Guid AccountId, int Points);
