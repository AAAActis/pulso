using System.Net;
using System.Text.Json;
using Dapper;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Pulso.Api;
using Xunit;

namespace Pulso.Tests;

/// <summary>Fallas encontradas en la revisión del 24/12/2026, probadas como en producción.</summary>
public class RegressionTests
{
    private static WebApplicationFactory<Program> Production() =>
        new PulsoWebApplicationFactory().WithWebHostBuilder(b => b.UseEnvironment("Production"));

    private static async Task<HttpStatusCode> SendAsync(HttpClient client, HttpMethod method, string path, string ip)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add("CF-Connecting-IP", ip);
        if (method == HttpMethod.Post)
            request.Content = new StringContent("{}", System.Text.Encoding.UTF8, "application/json");
        return (await client.SendAsync(request)).StatusCode;
    }

    [Fact]
    public async Task Summary_TwentyVisitors_NobodyIsRejected()
    {
        using var factory = Production();
        var client = factory.CreateClient();
        for (var i = 1; i <= 20; i++)
            (await SendAsync(client, HttpMethod.Get, "/api/v1/summary", $"203.0.113.{i}")).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Simulate_LimitIsPerVisitor()
    {
        using var factory = Production();
        var client = factory.CreateClient();
        const string path = "/api/v1/lab/simulate-failure";
        for (var i = 0; i < 5; i++)
            (await SendAsync(client, HttpMethod.Post, path, "203.0.113.1")).Should().Be(HttpStatusCode.OK);

        (await SendAsync(client, HttpMethod.Post, path, "203.0.113.1")).Should().Be(HttpStatusCode.TooManyRequests);
        (await SendAsync(client, HttpMethod.Post, path, "203.0.113.2")).Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task HitRatio_IsMeasured()
    {
        using var factory = new PulsoWebApplicationFactory();
        var client = factory.CreateClient();
        for (var i = 0; i < 4; i++) await client.GetAsync("/api/v1/services");

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/v1/services"));
        // 5 lecturas: la primera va a la base y las otras 4 salen del caché
        doc.RootElement.GetProperty("lab").GetProperty("hitRatioPercent").GetDouble().Should().Be(80);
    }

    [Fact]
    public async Task GlobalStatus_ReflectsAServiceThatIsDownNow()
    {
        using var factory = new PulsoWebApplicationFactory();
        var client = factory.CreateClient();
        // El monitor corre al arrancar, sin URLs configuradas: se pisa con un chequeo posterior conocido
        await Database.InsertCheckResultsAsync(
            new[] { "nutrition-app", "n8n-automation", "santiago-portfolio", "api-gateway", "demo-service" }
                .Select(id => new CheckResult(id, DateTime.UtcNow.AddMinutes(1), id != "nutrition-app", id != "nutrition-app", 1, 1,
                    id == "nutrition-app" ? "DESCONECTADO" : "UP")));

        using var doc = JsonDocument.Parse(await client.GetStringAsync("/api/v1/summary"));
        doc.RootElement.GetProperty("globalStatus").GetString().Should().Be("degraded");
        doc.RootElement.GetProperty("globalLabel").GetString().Should().Be("1 servicio con problemas");
    }

    [Fact]
    public async Task Bars_WithOneCheckPerMinute_ShowTheLastHours()
    {
        var path = Path.Combine(Path.GetTempPath(), $"pulso_test_{Guid.NewGuid()}.db");
        Database.SetConnectionStringForTesting($"Data Source={path};Pooling=false;");
        try
        {
            await Database.InitializeAsync();
            await using (var c = new SqliteConnection(Database.GetConnectionString())) await c.ExecuteAsync("DELETE FROM check_results;");

            var now = DateTime.UtcNow;
            // 22 h de chequeos por minuto; caído las últimas 2 h, y con una falla suelta hace 10,5 h
            await Database.InsertCheckResultsAsync(Enumerable.Range(1, 22 * 60 - 1).Select(m =>
                new CheckResult("x", now.AddMinutes(-m), true, true, 1, 1, m < 120 || m == 630 ? "DESCONECTADO" : "UP")));

            var bars = await Database.GetBars24hAsync("x");

            bars.Should().HaveCount(24);
            bars.Take(2).Should().AllBe("dimmed");
            bars.Skip(22).Should().AllBe("down");
            bars[13].Should().Be("warn");
            bars.Where((_, i) => i is >= 2 and < 22 and not 13).Should().AllBe("ok");
        }
        finally { File.Delete(path); }
    }
}
