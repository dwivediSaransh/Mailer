using System.Net;
using System.Reflection;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Mailer.Tests;

public sealed class SmokeTests
{
    private static WebApplicationFactory<global::Program> CreateApi() => new WebApplicationFactory<global::Program>();

    [Fact]
    public async Task Api_health_endpoint_returns_ok()
    {
        using WebApplicationFactory<global::Program> factory = CreateApi();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        string json = await response.Content.ReadAsStringAsync();
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal("ok", document.RootElement.GetProperty("status").GetString());
    }

    [Fact]
    public async Task Unknown_route_returns_not_found()
    {
        using WebApplicationFactory<global::Program> factory = CreateApi();
        using HttpClient client = factory.CreateClient();

        using HttpResponseMessage response = await client.GetAsync("/health-not-mapped");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public void AllReferencedProjectsProduceAssemblies()
    {
        string[] assemblyNames =
        [
            "Mailer.Contracts",
            "Mailer.Domain",
            "Mailer.Ports",
            "Mailer.Application",
            "Mailer.Infrastructure",
            "Mailer.Persistence.PostgreSql",
            "Mailer.Transport.Fake",
            "Mailer.Transport.Ses",
            "Mailer.Api",
            "Mailer.Worker"
        ];

        foreach (string assemblyName in assemblyNames)
        {
            string assemblyPath = Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll");
            Assert.True(File.Exists(assemblyPath), $"{assemblyName} assembly was not copied to the test output.");
            Assert.Equal(assemblyName, Assembly.Load(assemblyName).GetName().Name);
        }
    }
}