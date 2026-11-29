namespace Koch.Gateway.Proxy;

public interface IApiWarmup
{
    void Wake();
}

/// <summary>
/// Wakes <c>Koch.Api</c> in the background when the gateway starts or an authenticated member arrives,
/// so Container Apps scales it from zero in parallel rather than waiting for the first sync request.
/// </summary>
public sealed partial class ApiWarmup(
    IHttpClientFactory httpClients,
    IConfiguration configuration,
    TimeProvider clock,
    ILogger<ApiWarmup> logger)
    : IApiWarmup, IHostedService, IDisposable
{
    public const string ClientName = "api-warmup";
    public static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private readonly Uri? healthUri = configuration["Services:Api"] is { Length: > 0 } address
        ? new Uri(new Uri(address.TrimEnd('/') + "/"), "healthz")
        : null;
    private readonly Lock gate = new();
    private readonly CancellationTokenSource shutdown = new();
    private bool inFlight;
    private DateTimeOffset? lastCompleted;
    private bool disposed;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Wake();
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        lock (gate)
        {
            if (!disposed) shutdown.Cancel();
        }
        return Task.CompletedTask;
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            shutdown.Cancel();
            shutdown.Dispose();
        }
    }

    public void Wake()
    {
        if (healthUri is null) return;
        lock (gate)
        {
            if (disposed || inFlight || (lastCompleted is { } last && clock.GetUtcNow() - last < Cooldown))
                return;
            inFlight = true;
        }
        _ = PingAsync(healthUri);
    }

    private async Task PingAsync(Uri uri)
    {
        try
        {
            CancellationTokenSource timeout;
            lock (gate)
            {
                if (disposed) return;
                timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            }
            using (timeout)
            {
                timeout.CancelAfter(RequestTimeout);
                using var client = httpClients.CreateClient(ClientName);
                using var response = await client.GetAsync(uri, timeout.Token);
            }
        }
        catch (HttpRequestException e)
        {
            WarmupFailed(logger, e);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            // Host shutdown or warm-up timeout; normal during cold-start races.
        }
        finally
        {
            lock (gate)
            {
                inFlight = false;
                lastCompleted = clock.GetUtcNow();
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Debug, Message = "API warm-up ping failed.")]
    private static partial void WarmupFailed(ILogger logger, Exception exception);
}
