using System.Text.Json;
using Koch.Contracts;
using Microsoft.AspNetCore.Http.Features;

namespace Koch.Api.Recipes;

public static class ScanEndpoint
{
    public static async Task<IResult> Handle(
        HttpRequest http,
        IRecipeScanner scanner,
        CancellationToken cancellationToken)
    {
        if (!http.HasJsonContentType()) return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);

        if (http.HttpContext.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodyLimit)
            bodyLimit.MaxRequestBodySize = RecipeScanLimits.MaxRequestBytes;

        ScanRecipeRequestJson? json;
        try
        {
            json = await http.ReadFromJsonAsync(RecipesJson.Default.ScanRecipeRequestJson, cancellationToken);
        }
        catch (BadHttpRequestException e) when (e.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        catch (Exception e) when (e is JsonException or BadHttpRequestException)
        {
            return Results.BadRequest();
        }

        if (json is null || json.Images.Count is < 1 or > RecipeScanLimits.MaxImages)
            return Results.BadRequest();

        var images = new List<ScanImage>(json.Images.Count);
        long totalBytes = 0;
        foreach (var image in json.Images)
        {
            if (image is null || !RecipeScanLimits.IsAllowedMediaType(image.MediaType) || string.IsNullOrWhiteSpace(image.Base64Data))
                return Results.BadRequest();

            byte[] bytes;
            try
            {
                bytes = Convert.FromBase64String(image.Base64Data);
            }
            catch (FormatException)
            {
                return Results.BadRequest();
            }

            if (bytes.Length is < 1 or > RecipeScanLimits.MaxImageBytes)
                return Results.BadRequest();

            totalBytes += bytes.Length;
            if (totalBytes > RecipeScanLimits.MaxTotalImageBytes)
                return Results.BadRequest();

            if (!HasExpectedMagicBytes(image.MediaType, bytes))
                return Results.BadRequest();

            images.Add(new ScanImage(image.MediaType.ToLowerInvariant(), bytes));
        }

        try
        {
            var scanned = await scanner.ScanAsync(images, cancellationToken);
            return Results.Json(scanned, RecipesJson.Default.ScannedRecipeJson);
        }
        catch (RecipeScanUnreadableException)
        {
            return Results.StatusCode(StatusCodes.Status422UnprocessableEntity);
        }
        catch (RecipeScanUnavailableException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static bool HasExpectedMagicBytes(string mediaType, ReadOnlySpan<byte> bytes)
    {
        if (mediaType.Equals("image/jpeg", StringComparison.OrdinalIgnoreCase))
            return bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF;

        if (mediaType.Equals("image/png", StringComparison.OrdinalIgnoreCase))
            return bytes.Length >= 8
                && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47
                && bytes[4] == 0x0D && bytes[5] == 0x0A && bytes[6] == 0x1A && bytes[7] == 0x0A;

        if (mediaType.Equals("image/webp", StringComparison.OrdinalIgnoreCase))
            return bytes.Length >= 12
                && bytes[0] == (byte)'R' && bytes[1] == (byte)'I' && bytes[2] == (byte)'F' && bytes[3] == (byte)'F'
                && bytes[8] == (byte)'W' && bytes[9] == (byte)'E' && bytes[10] == (byte)'B' && bytes[11] == (byte)'P';

        return false;
    }
}
