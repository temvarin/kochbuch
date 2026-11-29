using Azure.Identity;

namespace Koch.Api.Storage;

/// <summary>
/// Pre-acquires the Managed Identity token and opens the Blob Storage TLS connection while the API container starts,
/// so the first sync request does not pay that latency after the cold container finishes booting.
/// </summary>
public sealed partial class StorageWarmup(
    [FromKeyedServices("recipes")] IDocumentRows rows,
    ILogger<StorageWarmup> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await rows.CanReadAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            // Host is shutting down.
        }
        catch (Exception e) when (e is AuthenticationFailedException or HttpRequestException)
        {
            WarmupFailed(logger, e);
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "Storage warm-up could not reach Blob Storage.")]
    private static partial void WarmupFailed(ILogger logger, Exception exception);
}
