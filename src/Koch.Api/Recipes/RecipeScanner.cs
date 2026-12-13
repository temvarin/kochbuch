using Koch.Contracts;

namespace Koch.Api.Recipes;

public sealed record ScanImage(string MediaType, ReadOnlyMemory<byte> Bytes);

public interface IRecipeScanner
{
    Task<ScannedRecipeJson> ScanAsync(IReadOnlyList<ScanImage> images, CancellationToken cancellationToken = default);
}

public sealed class RecipeScanUnreadableException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class RecipeScanUnavailableException(string message, Exception? inner = null) : Exception(message, inner);

internal sealed class UnconfiguredRecipeScanner : IRecipeScanner
{
    public Task<ScannedRecipeJson> ScanAsync(IReadOnlyList<ScanImage> images, CancellationToken cancellationToken = default) =>
        throw new RecipeScanUnavailableException("AI recipe scanning is not configured.");
}
