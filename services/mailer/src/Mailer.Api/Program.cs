var builder = WebApplication.CreateBuilder(args);

// Health skeleton only: no transport, provider, queue or data access is composed yet.
var app = builder.Build();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.Logger.LogInformation("Mailer API host started; GET /health is available.");

app.Run();

public partial class Program
{
}