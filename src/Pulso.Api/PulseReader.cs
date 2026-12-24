using Dapper;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Caching.Hybrid;

namespace Pulso.Api;

/// <summary>
/// Arma los datos del dashboard. Lo usan los endpoints REST y el stream SSE,
/// así los tres muestran lo mismo. Lo que viene de la base se cachea; el estado
/// del laboratorio va siempre en vivo.
/// </summary>
public sealed class PulseReader(HybridCache cache, LabStateService lab)
{
    private static readonly (string Id, string Name)[] Services =
    [
        ("nutrition-app", "Nutrition App"),
        ("n8n-automation", "n8n Automation"),
        ("santiago-portfolio", "Santiago Portfolio"),
        ("api-gateway", "API Gateway"),
        ("demo-service", "Demo Service")
    ];

    public async Task<SummaryDto> GetSummaryAsync(CancellationToken ct)
    {
        var summary = await GetCachedAsync("summary", async token =>
        {
            double uptime24h = 0, uptime7d = 0;
            var serviciosArriba = 0;

            foreach (var (id, _) in Services)
            {
                uptime24h += await Database.CalculateUptime24hAsync(id, token);
                uptime7d += await Database.CalculateUptime7dAsync(id, token);

                var (internalOk, publicOk) = await GetLatestAsync(id, token);
                if (internalOk && publicOk) serviciosArriba++;
            }

            var (status, label) = DescribeGlobalStatus(serviciosArriba, Services.Length);

            return new SummaryDto(
                GlobalStatus: status,
                GlobalLabel: label,
                Uptime24h: Math.Round(uptime24h / Services.Length, 2),
                Uptime7d: Math.Round(uptime7d / Services.Length, 2),
                CacheHitRatio: lab.HitRatioPercent,
                SimulationActive: false,
                TimestampUtc: DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"));
        }, ct);

        return summary with { SimulationActive = lab.IsFailureSimulated() };
    }

    public async Task<ServicesResponseDto> GetServicesAsync(CancellationToken ct)
    {
        var services = await GetCachedAsync("services", async token =>
        {
            var list = new List<ServiceDto>();
            foreach (var (id, name) in Services)
            {
                var (internalOk, publicOk) = await GetLatestAsync(id, token);
                list.Add(new ServiceDto(
                    Id: id,
                    Name: name,
                    InternalStatus: internalOk ? "UP" : "DOWN",
                    PublicStatus: publicOk ? "UP" : "DOWN",
                    Uptime24h: await Database.CalculateUptime24hAsync(id, token),
                    Bars24h: await Database.GetBars24hAsync(id, token)));
            }
            return list;
        }, ct);

        return new ServicesResponseDto(
            CacheStatus: "HIT",
            StaleWhileRevalidate: lab.StaleWhileRevalidateActive,
            Services: services,
            Lab: await GetLabAsync(ct));
    }

    public async Task<LabDto> GetLabAsync(CancellationToken ct)
    {
        var (p50, p95) = await Database.GetLatencyPercentilesAsync(ct);
        var simulando = lab.IsFailureSimulated();
        var hasta = lab.SimulateFailureUntil;

        return new LabDto(
            LatencySeries: [new(p50, p95)],
            CurrentP50Ms: p50,
            CurrentP95Ms: p95,
            CacheAvailabilityPercent: 100.0, // HybridCache siempre tiene el nivel en memoria
            HitRatioPercent: lab.HitRatioPercent,
            StaleWhileRevalidateActive: lab.StaleWhileRevalidateActive,
            CircuitBreakerState: lab.IsCircuitBreakerOpen ? "OPEN" : "CLOSED",
            SimulationActive: simulando,
            SimulationRemainingSeconds: hasta.HasValue
                ? Math.Max(0, (int)(hasta.Value - DateTimeOffset.UtcNow).TotalSeconds)
                : 0);
    }

    /// <summary>El cartel general sale del último chequeo de cada servicio, no del promedio del día.</summary>
    public static (string Status, string Label) DescribeGlobalStatus(int up, int total) =>
        up == total ? ("healthy", "Sistemas Operativos")
        : up == 0 ? ("critical", "Crítico")
        : ("degraded", total - up == 1 ? "1 servicio con problemas" : $"{total - up} servicios con problemas");

    private async Task<T> GetCachedAsync<T>(string key, Func<CancellationToken, Task<T>> load, CancellationToken ct)
    {
        var miss = false;
        var value = await cache.GetOrCreateAsync(key, async token =>
        {
            miss = true;
            return await load(token);
        }, cancellationToken: ct);

        if (miss) lab.IncrementCacheMisses();
        else lab.IncrementCacheHits();

        return value;
    }

    private static async Task<(bool InternalOk, bool PublicOk)> GetLatestAsync(string id, CancellationToken ct)
    {
        await using var connection = new SqliteConnection(Database.GetConnectionString());
        await connection.OpenAsync(ct);
        var row = await connection.QueryFirstOrDefaultAsync<(long InternalOk, long PublicOk)?>(
            "SELECT internal_ok, public_ok FROM check_results WHERE service_id = @id ORDER BY checked_at_utc DESC LIMIT 1;",
            new { id });
        return row is { } r ? (r.InternalOk == 1, r.PublicOk == 1) : (false, false);
    }
}
