using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Koch.App.Account;
using Koch.App.Shell;
using Koch.Contracts;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;

namespace Koch.App.Recipes;

public sealed class RecipeScanException(string message, Exception? inner = null) : Exception(message, inner);

public sealed class RecipeScanService(HttpClient http, AccountService account, AppText text)
{
    public async Task<ScannedRecipeJson> ScanAsync(IReadOnlyList<IBrowserFile> files, CancellationToken cancellationToken = default)
    {
        if (files.Count is < 1 or > RecipeScanLimits.MaxImages)
        {
            throw new RecipeScanException(text.Pick(
                $"Bitte höchstens {RecipeScanLimits.MaxImages} Fotos wählen.",
                $"Выберите не больше {RecipeScanLimits.MaxImages} фото."));
        }

        var encoded = new List<ScanImageJson>(files.Count);
        long totalBytes = 0;
        foreach (var file in files)
        {
            if (file.ContentType is { Length: > 0 } contentType && !RecipeScanLimits.IsAllowedMediaType(contentType))
            {
                throw new RecipeScanException(text.Pick(
                    "Bitte JPEG-, PNG- oder WebP-Fotos wählen.",
                    "Выберите фото в формате JPEG, PNG или WebP."));
            }
            if (file.Size > PhotoPaths.MaxUploadBytes)
            {
                throw new RecipeScanException(text.Pick(
                    $"Das Foto ist zu groß (höchstens {PhotoPaths.MaxUploadBytes / 1024 / 1024} MB).",
                    $"Фото слишком большое (не больше {PhotoPaths.MaxUploadBytes / 1024 / 1024} МБ)."));
            }

            var (mediaType, bytes) = await ReadImageAsync(file, cancellationToken);
            if (bytes.Length > RecipeScanLimits.MaxImageBytes)
            {
                throw new RecipeScanException(text.Pick(
                    $"Das Foto ist zu groß (höchstens {RecipeScanLimits.MaxImageBytes / 1024 / 1024} MB).",
                    $"Фото слишком большое (не больше {RecipeScanLimits.MaxImageBytes / 1024 / 1024} МБ)."));
            }

            totalBytes += bytes.Length;
            if (totalBytes > RecipeScanLimits.MaxTotalImageBytes)
            {
                throw new RecipeScanException(text.Pick(
                    $"Die Fotos sind zusammen zu groß (höchstens {RecipeScanLimits.MaxTotalImageBytes / 1024 / 1024} MB).",
                    $"Общий размер фото слишком большой (не больше {RecipeScanLimits.MaxTotalImageBytes / 1024 / 1024} МБ)."));
            }

            encoded.Add(new ScanImageJson(mediaType, Convert.ToBase64String(bytes)));
        }

        try
        {
            using var response = await http.PostAsJsonAsync(
                new Uri("api/recipes/scan", UriKind.Relative),
                new ScanRecipeRequestJson(encoded),
                RecipesJson.Default.ScanRecipeRequestJson,
                cancellationToken);

            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                account.SignedOut();
                throw new RecipeScanException(text.Pick(
                    "Deine Anmeldung ist abgelaufen – bitte neu anmelden.",
                    "Сессия истекла — войдите снова."));
            }
            if (response.StatusCode == HttpStatusCode.Forbidden)
            {
                account.NotMember();
                throw new RecipeScanException(text.Pick(
                    "Dieses Konto gehört nicht zum Haushalt.",
                    "Этот аккаунт не добавлен в список пользователей."));
            }
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new RecipeScanException(text.Pick(
                    "Auf dem Foto war kein Rezept zu erkennen.",
                    "На фото не удалось распознать рецепт."));
            }
            if (response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge)
            {
                throw new RecipeScanException(text.Pick(
                    "Das Foto konnte nicht gelesen werden. Bitte JPEG, PNG oder WebP wählen.",
                    "Не удалось прочитать фото. Выберите JPEG, PNG или WebP."));
            }

            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync(RecipesJson.Default.ScannedRecipeJson, cancellationToken)
                ?? throw new JsonException("Empty scan response.");
        }
        catch (RecipeScanException)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or TaskCanceledException or IOException)
        {
            throw new RecipeScanException(text.Pick(
                "Das Rezept konnte gerade nicht erkannt werden. Ohne Verbindung geht das nicht.",
                "Сейчас не удалось распознать рецепт. Без подключения это невозможно."), e);
        }
    }

    private async Task<(string MediaType, byte[] Bytes)> ReadImageAsync(IBrowserFile file, CancellationToken cancellationToken)
    {
        try
        {
            var resized = await file.RequestImageFileAsync("image/jpeg", 1600, 1600);
            await using var resizedStream = resized.OpenReadStream(RecipeScanLimits.MaxImageBytes, cancellationToken);
            using var memory = new MemoryStream();
            await resizedStream.CopyToAsync(memory, cancellationToken);
            if (memory.Length > 0) return ("image/jpeg", memory.ToArray());
        }
        catch (Exception e) when (e is JSException or NotSupportedException or InvalidOperationException)
        {
            // Browser canvas resizing is unavailable in tests or unsupported formats; fall back to the raw file.
        }

        if (file.Size > RecipeScanLimits.MaxImageBytes)
        {
            throw new RecipeScanException(text.Pick(
                $"Das Foto ist zu groß (höchstens {RecipeScanLimits.MaxImageBytes / 1024 / 1024} MB).",
                $"Фото слишком большое (не больше {RecipeScanLimits.MaxImageBytes / 1024 / 1024} МБ)."));
        }

        await using var rawStream = file.OpenReadStream(RecipeScanLimits.MaxImageBytes, cancellationToken);
        using var rawMemory = new MemoryStream();
        await rawStream.CopyToAsync(rawMemory, cancellationToken);
        var mediaType = RecipeScanLimits.IsAllowedMediaType(file.ContentType) ? file.ContentType : "image/jpeg";
        return (mediaType, rawMemory.ToArray());
    }
}
