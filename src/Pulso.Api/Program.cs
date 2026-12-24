using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Data.Sqlite;
using System.Net.Http.Headers;
using System.Text;
using System.Threading.RateLimiting;
using Pulso.Api;
using Polly;
using Dapper;

var builder = WebApplication.CreateBuilder(args);

// ─── Configuración de servicios ───

builder.Services.AddHybridCache(options =>
{
    options.DefaultEntryOptions = new HybridCacheEntryOptions
    {
        Expiration = TimeSpan.FromSeconds(60),
        LocalCacheExpiration = TimeSpan.FromSeconds(15)
    };
});

// Redis L2 cache for HybridCache (optional - falls back to L1 only if unavailable)
// docker-compose.prod.yml la pasa como Redis__Configuration
var redisConn = builder.Configuration.GetConnectionString("Redis") ?? builder.Configuration["Redis:Configuration"];
if (!string.IsNullOrWhiteSpace(redisConn))
{
    builder.Services.AddStackExchangeRedisCache(options =>
    {
        // Si Redis no responde, el dashboard sigue con la memoria: que no espere los 5 s por defecto
        var redis = StackExchange.Redis.ConfigurationOptions.Parse(redisConn);
        redis.AbortOnConnectFail = false;
        redis.ConnectTimeout = 500;
        redis.AsyncTimeout = 500;
        redis.BacklogPolicy = StackExchange.Redis.BacklogPolicy.FailFast;
        options.ConfigurationOptions = redis;
        options.InstanceName = "pulso:"; // prefijo que tiene permitido en el Redis compartido
    });
}

builder.Services.AddHttpClient("monitor", client =>
{
    client.Timeout = TimeSpan.FromSeconds(3);
    client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
})
.AddStandardResilienceHandler(options =>
{
    options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(3);
    options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(2);
    options.Retry.MaxRetryAttempts = 1;
    options.Retry.Delay = TimeSpan.FromMilliseconds(200);
    options.Retry.BackoffType = DelayBackoffType.Exponential;
    options.Retry.UseJitter = true;
    options.CircuitBreaker.SamplingDuration = TimeSpan.FromSeconds(30);
    options.CircuitBreaker.MinimumThroughput = 5;
    options.CircuitBreaker.FailureRatio = 0.5;
});

builder.Services.AddSingleton<LabStateService>();
builder.Services.AddSingleton<PulseReader>();
builder.Services.AddHostedService<MonitorWorker>();

// ─── Rate Limiting ───
var globalRateLimit = builder.Environment.IsDevelopment() ? 10000 : builder.Configuration.GetValue("RateLimit:GlobalPermitLimit", 60);
var labRateLimit = builder.Configuration.GetValue("RateLimit:LabPermitLimit", 5);

// Detrás de Cloudflare la IP real viene en este header
static string ClientIp(HttpContext ctx) =>
    ctx.Request.Headers["CF-Connecting-IP"].FirstOrDefault()
    ?? ctx.Connection.RemoteIpAddress?.ToString()
    ?? "unknown";

builder.Services.AddRateLimiter(options =>
{
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
    {
        return RateLimitPartition.GetFixedWindowLimiter(ClientIp(ctx), _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = globalRateLimit,
            Window = TimeSpan.FromMinutes(1),
            QueueProcessingOrder = QueueProcessingOrder.OldestFirst,
            QueueLimit = 0
        });
    });

    // Por IP: con un límite compartido, un visitante dejaba sin cupo a todos los demás
    options.AddPolicy("lab-simulate", ctx => RateLimitPartition.GetFixedWindowLimiter(ClientIp(ctx), _ => new FixedWindowRateLimiterOptions
    {
        PermitLimit = labRateLimit,
        Window = TimeSpan.FromMinutes(1),
        QueueLimit = 0
    }));

    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
});

// ─── CORS ───
var configuredOrigin = builder.Configuration["Cors:AllowedOrigin"];
var allowedOrigin = string.IsNullOrWhiteSpace(configuredOrigin) ? "https://s-portfolio.bbasolutions.ar" : configuredOrigin;
builder.Services.AddCors(options =>
{
    options.AddPolicy("strict", policy =>
    {
        policy.WithOrigins(allowedOrigin)
              .AllowAnyHeader()
              .AllowAnyMethod()
              .AllowCredentials()
              .SetPreflightMaxAge(TimeSpan.FromHours(1));
    });

    if (builder.Environment.IsDevelopment())
    {
        options.AddPolicy("dev", policy =>
        {
            policy.WithOrigins("http://localhost:5000", "http://localhost:5001", "http://127.0.0.1:5000", "http://127.0.0.1:5001")
                  .AllowAnyHeader()
                  .AllowAnyMethod()
                  .AllowCredentials();
        });
    }
});

// ─── ProblemDetails (RFC 9457) ───
builder.Services.AddProblemDetails(options =>
{
    options.CustomizeProblemDetails = ctx =>
    {
        ctx.ProblemDetails.Instance = ctx.HttpContext.Request.Path;
        ctx.ProblemDetails.Extensions["traceId"] = ctx.HttpContext.TraceIdentifier;
    };
});

var app = builder.Build();

// ─── Middleware pipeline ───

// Security Headers
app.Use(async (context, next) =>
{
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    context.Response.Headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
    context.Response.Headers["Permissions-Policy"] = "accelerometer=(), camera=(), geolocation=(), gyroscope=(), magnetometer=(), microphone=(), payment=(), usb=()";

    var csp = "default-src 'self'; " +
              "script-src 'self' 'unsafe-inline'; " +
              "style-src 'self' 'unsafe-inline'; " +
              "img-src 'self' data:; " +
              "font-src 'self'; " +
              "connect-src 'self'; " +
              "frame-ancestors 'none'; " +
              "base-uri 'self'; " +
              "form-action 'self'";
    context.Response.Headers["Content-Security-Policy"] = csp;

    await next();
});

app.UseExceptionHandler("/error");
app.Map("/error", (HttpContext ctx) => Results.Problem(instance: ctx.Request.Path, extensions: new Dictionary<string, object?> { ["traceId"] = ctx.TraceIdentifier }));
app.UseStatusCodePages();

if (app.Environment.IsDevelopment())
{
    app.UseCors("dev");
    // Rate limiting disabled in Development for testing
}
else
{
    app.UseCors("strict");
    app.UseRateLimiter();
}

// Middleware de medición de latencia real
app.Use(async (context, next) =>
{
    var labState = context.RequestServices.GetRequiredService<LabStateService>();
    var sw = System.Diagnostics.Stopwatch.StartNew();

    try
    {
        await next();
    }
    finally
    {
        sw.Stop();
        if (context.Request.Path.StartsWithSegments("/api/v1"))
        {
            labState.RecordLatency((int)sw.ElapsedMilliseconds);
        }
    }
});

// ─── Health Endpoints ───
app.MapGet("/health/live", () => new HealthResponse("Healthy"))
   .AllowAnonymous()
   .DisableRateLimiting();

app.MapGet("/health/ready", async (HttpContext ctx) =>
{
    try
    {
        await using var connection = new Microsoft.Data.Sqlite.SqliteConnection(Database.GetConnectionString());
        await connection.OpenAsync();
        return Results.Ok(new HealthResponse("Healthy"));
    }
    catch
    {
        return Results.Problem("Database not ready", statusCode: 503);
    }
})
   .AllowAnonymous()
   .DisableRateLimiting();

// ─── Helpers para ETag ───
static string ComputeETag(object obj)
{
    var json = System.Text.Json.JsonSerializer.Serialize(obj);
    using var sha = System.Security.Cryptography.SHA256.Create();
    var hash = sha.ComputeHash(Encoding.UTF8.GetBytes(json));
    return $"\"{Convert.ToHexString(hash)[..16]}\"";
}

// ─── Endpoint /api/v1/summary ───
app.MapGet("/api/v1/summary", async (HttpContext ctx, PulseReader reader, CancellationToken ct) =>
{
    var etag = ctx.Request.Headers.IfNoneMatch.FirstOrDefault();
    var summary = await reader.GetSummaryAsync(ct);

    var currentETag = ComputeETag(summary);

    if (etag == currentETag)
    {
        return Results.StatusCode(StatusCodes.Status304NotModified);
    }

    ctx.Response.Headers.ETag = currentETag;
    ctx.Response.Headers.CacheControl = "public, max-age=15, stale-while-revalidate=60";

    return Results.Ok(summary);
})
.RequireCors(app.Environment.IsDevelopment() ? "dev" : "strict"); // Alcanza con el límite global por IP

// ─── Endpoint /api/v1/services ───
app.MapGet("/api/v1/services", async (HttpContext ctx, PulseReader reader, CancellationToken ct) =>
{
    var servicesResponse = await reader.GetServicesAsync(ct);

    ctx.Response.Headers.CacheControl = "public, max-age=15, stale-while-revalidate=60";
    return Results.Ok(servicesResponse);
})
.RequireCors(app.Environment.IsDevelopment() ? "dev" : "strict");

// ─── SSE Endpoint /api/v1/stream ───
app.MapGet("/api/v1/stream", async (HttpContext ctx, PulseReader reader, CancellationToken ct) =>
{
    ctx.Response.Headers.ContentType = "text/event-stream";
    ctx.Response.Headers.CacheControl = "no-cache";
    ctx.Response.Headers.Connection = "keep-alive";

    var jsonOptions = new System.Text.Json.JsonSerializerOptions
    {
        PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase
    };

    try
    {
        // El primer evento sale enseguida; después, uno cada 3 s
        while (!ct.IsCancellationRequested)
        {
            var summary = await reader.GetSummaryAsync(ct);
            var services = await reader.GetServicesAsync(ct);
            var json = System.Text.Json.JsonSerializer.Serialize(new PulseEvent(summary, services, services.Lab), jsonOptions);

            await ctx.Response.WriteAsync($"event: pulse\ndata: {json}\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
            await Task.Delay(3000, ct);
        }
    }
    catch (OperationCanceledException) { }
    catch (Exception ex)
    {
        app.Logger.LogError(ex, "Error en el stream SSE");
    }
})
.RequireCors(app.Environment.IsDevelopment() ? "dev" : "strict")
.AllowAnonymous()
.DisableRateLimiting();

// ─── Endpoint /api/v1/lab/simulate-failure ───
app.MapPost("/api/v1/lab/simulate-failure", async (SimulateFailureRequest req, HttpContext ctx, CancellationToken ct) =>
{
    var labState = ctx.RequestServices.GetRequiredService<LabStateService>();
    var response = labState.StartFailureSimulation(45);

    // Invalidate cache to force fresh data on next request
    var cache = ctx.RequestServices.GetRequiredService<HybridCache>();
    await cache.RemoveAsync("summary", ct);
    await cache.RemoveAsync("services", ct);

    return Results.Ok(response);
})
.RequireCors(app.Environment.IsDevelopment() ? "dev" : "strict")
.RequireRateLimiting("lab-simulate");

// ─── Static files ───
app.UseDefaultFiles();
app.UseStaticFiles();

// Configure database connection string from configuration (for Docker /data mount)
var config = app.Services.GetRequiredService<IConfiguration>();
var dbPath = config.GetConnectionString("Default") ?? "Data Source=./data/pulso.db;Cache=Shared;Pooling=true;";
Database.SetConnectionStringForTesting(dbPath);

await Database.InitializeAsync(app.Lifetime.ApplicationStopping);

await app.RunAsync();

public sealed record HealthResponse(string Status);