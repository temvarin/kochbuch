using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using Azure.Core;
using Azure.Identity;
using Koch.Contracts;
using Koch.Domain.Measures;

namespace Koch.Api.Recipes;

public sealed record AzureOpenAiOptions(Uri Endpoint, string Deployment, string? ReasoningEffort);

public sealed partial class AzureOpenAiRecipeScanner(
    IHttpClientFactory httpFactory,
    TokenCredential credential,
    AzureOpenAiOptions options,
    ILogger<AzureOpenAiRecipeScanner> logger) : IRecipeScanner
{
    public const string ClientName = "azure-openai";
    private static readonly TokenRequestContext CognitiveServicesScope = new(["https://cognitiveservices.azure.com/.default"]);
    private static readonly JsonElement ResponseFormatSchema = BuildSchema();

    private const string SystemPrompt =
        """
        Extract one cooking recipe from the 1 to 10 provided photo(s). Multiple photos may be consecutive pages of the same recipe.
        Preserve the exact original language of the photo(s) for title, ingredient names, notes, and steps — do NOT translate.
        Map each ingredient's unit to one of these exact codes only: g, kg, ml, l, TL, EL, Stück, Dose, Bund, Zehe, Prise, Packung, Scheibe, Glas.
        Put preparation qualifiers (e.g. "festkochend", "fein gehackt", "мелко нарезанный") into "note", keeping "ingredient" clean.
        Set "amount" and "unit" to null for unmeasured ingredients ("nach Geschmack", "по вкусу", "to taste").
        Convert fractions and ranges (e.g. "½", "2–3") to decimal numbers.
        Group the recipe into 4 to 8 logical cooking phases — one phase per entry in "steps" (never 15–30 tiny single-action steps).
        For a simple phase (1–2 quick actions), write a concise plain paragraph.
        For a multi-action phase (3+ actions, e.g. making a sauce or dough), start with a short phase title line ending with ":" followed by 2–5 concise "- " bullet lines (one action per line, no nested bullets, no numbered prefixes).
        Keep all temperatures, times, and exact ingredient names from "lines" so cook mode highlights them.
        If the photo(s) do not contain a readable recipe, set "readable" to false.
        """;

    public async Task<ScannedRecipeJson> ScanAsync(IReadOnlyList<ScanImage> images, CancellationToken cancellationToken = default)
    {
        var started = Stopwatch.GetTimestamp();
        AccessToken token;
        try
        {
            token = await credential.GetTokenAsync(CognitiveServicesScope, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is AuthenticationFailedException or CredentialUnavailableException)
        {
            AuthFailed(logger, e);
            throw new RecipeScanUnavailableException("Failed to acquire an AI access token.", e);
        }

        var userParts = new List<ChatContentPart>(images.Count + 1)
        {
            new("text", "Extract the recipe from the provided photo(s).", null),
        };
        foreach (var image in images)
        {
            var dataUrl = $"data:{image.MediaType};base64,{Convert.ToBase64String(image.Bytes.Span)}";
            userParts.Add(new("image_url", null, new ChatImageUrl(dataUrl, "high")));
        }

        var reasoning = string.IsNullOrWhiteSpace(options.ReasoningEffort) ? null : options.ReasoningEffort.Trim();
        var requestBody = new ChatCompletionsRequest(
            options.Deployment,
            [
                new("system", JsonSerializer.SerializeToElement(SystemPrompt, AzureOpenAiJson.Default.String)),
                new("user", JsonSerializer.SerializeToElement(userParts, AzureOpenAiJson.Default.ListChatContentPart)),
            ],
            new ChatResponseFormat("json_schema", new ChatJsonSchema("recipe_extraction", true, ResponseFormatSchema)),
            MaxCompletionTokens: 4096,
            ReasoningEffort: reasoning);

        var endpoint = new Uri(EnsureTrailingSlash(options.Endpoint), "openai/v1/chat/completions");
        using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(requestBody, AzureOpenAiJson.Default.ChatCompletionsRequest),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Token);

        HttpResponseMessage response;
        try
        {
            using var client = httpFactory.CreateClient(ClientName);
            response = await client.SendAsync(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            UpstreamTransportFailed(logger, images.Count, Stopwatch.GetElapsedTime(started).TotalMilliseconds, e);
            throw new RecipeScanUnavailableException("The AI service could not be reached.", e);
        }

        using (response)
        {
            var elapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            if (!response.IsSuccessStatusCode)
            {
                UpstreamHttpError(logger, (int)response.StatusCode, images.Count, elapsedMs);
                throw new RecipeScanUnavailableException($"AI service returned HTTP {(int)response.StatusCode}.");
            }

            ChatCompletionsResponse? completion;
            try
            {
                completion = await response.Content.ReadFromJsonAsync(AzureOpenAiJson.Default.ChatCompletionsResponse, cancellationToken);
            }
            catch (JsonException e)
            {
                InvalidCompletionPayload(logger, images.Count, elapsedMs, e);
                throw new RecipeScanUnreadableException("AI response was not valid JSON.", e);
            }

            var message = completion?.Choices is { Count: > 0 } choices ? choices[0].Message : null;
            if (message is null || !string.IsNullOrWhiteSpace(message.Refusal) || string.IsNullOrWhiteSpace(message.Content))
            {
                if (logger.IsEnabled(LogLevel.Information))
                {
                    var hasRefusal = !string.IsNullOrWhiteSpace(message?.Refusal);
                    UnreadableCompletion(logger, images.Count, elapsedMs, hasRefusal);
                }
                throw new RecipeScanUnreadableException("No recipe could be read from the photo(s).");
            }

            RawScannedRecipe? raw;
            try
            {
                raw = JsonSerializer.Deserialize(message.Content, AzureOpenAiJson.Default.RawScannedRecipe);
            }
            catch (JsonException e)
            {
                InvalidCompletionPayload(logger, images.Count, elapsedMs, e);
                throw new RecipeScanUnreadableException("AI recipe payload was not valid JSON.", e);
            }

            if (raw is null)
                throw new RecipeScanUnreadableException("AI recipe payload was empty.");

            var sanitized = RecipeScanSanitizer.Sanitize(raw);
            ScanCompleted(logger, images.Count, elapsedMs);
            return sanitized;
        }
    }

    private static Uri EnsureTrailingSlash(Uri endpoint) =>
        endpoint.AbsoluteUri.EndsWith('/') ? endpoint : new Uri(endpoint.AbsoluteUri + "/");

    private static JsonElement BuildSchema()
    {
        var unitCodes = Units.InOrder.Select(static u => u.Code()).ToArray();
        var unitSchema = new SchemaAnyOf([
            new SchemaProperty("string", Enum: unitCodes),
            new SchemaProperty("null"),
        ]);
        var lineSchema = new SchemaObject(
            "object",
            new Dictionary<string, JsonElement>
            {
                ["ingredient"] = JsonSerializer.SerializeToElement(new SchemaProperty("string"), AzureOpenAiJson.Default.SchemaProperty),
                ["amount"] = JsonSerializer.SerializeToElement(new SchemaMultiType(["number", "null"]), AzureOpenAiJson.Default.SchemaMultiType),
                ["unit"] = JsonSerializer.SerializeToElement(unitSchema, AzureOpenAiJson.Default.SchemaAnyOf),
                ["note"] = JsonSerializer.SerializeToElement(new SchemaProperty("string"), AzureOpenAiJson.Default.SchemaProperty),
            },
            ["ingredient", "amount", "unit", "note"],
            false);

        var rootSchema = new SchemaObject(
            "object",
            new Dictionary<string, JsonElement>
            {
                ["readable"] = JsonSerializer.SerializeToElement(new SchemaProperty("boolean"), AzureOpenAiJson.Default.SchemaProperty),
                ["title"] = JsonSerializer.SerializeToElement(new SchemaProperty("string"), AzureOpenAiJson.Default.SchemaProperty),
                ["servings"] = JsonSerializer.SerializeToElement(new SchemaMultiType(["integer", "null"]), AzureOpenAiJson.Default.SchemaMultiType),
                ["lines"] = JsonSerializer.SerializeToElement(
                    new SchemaArray("array", JsonSerializer.SerializeToElement(lineSchema, AzureOpenAiJson.Default.SchemaObject)),
                    AzureOpenAiJson.Default.SchemaArray),
                ["steps"] = JsonSerializer.SerializeToElement(
                    new SchemaArray(
                        "array",
                        JsonSerializer.SerializeToElement(new SchemaProperty("string"), AzureOpenAiJson.Default.SchemaProperty),
                        "4 to 8 logical cooking phases. Simple phases are plain paragraphs; multi-action phases use a short lead line ending with ':' followed by concise '- ' bullet lines."),
                    AzureOpenAiJson.Default.SchemaArray),
                ["notes"] = JsonSerializer.SerializeToElement(new SchemaProperty("string"), AzureOpenAiJson.Default.SchemaProperty),
            },
            ["readable", "title", "servings", "lines", "steps", "notes"],
            false);

        return JsonSerializer.SerializeToElement(rootSchema, AzureOpenAiJson.Default.SchemaObject);
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Failed to acquire Entra token for Azure AI Services.")]
    private static partial void AuthFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Azure AI request failed for {ImageCount} image(s) after {ElapsedMs:F0} ms.")]
    private static partial void UpstreamTransportFailed(ILogger logger, int imageCount, double elapsedMs, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Azure AI returned HTTP {StatusCode} for {ImageCount} image(s) after {ElapsedMs:F0} ms.")]
    private static partial void UpstreamHttpError(ILogger logger, int statusCode, int imageCount, double elapsedMs);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Azure AI returned malformed JSON for {ImageCount} image(s) after {ElapsedMs:F0} ms.")]
    private static partial void InvalidCompletionPayload(ILogger logger, int imageCount, double elapsedMs, Exception exception);

    [LoggerMessage(Level = LogLevel.Information, Message = "Azure AI could not read a recipe from {ImageCount} image(s) after {ElapsedMs:F0} ms (refusal={HasRefusal}).")]
    private static partial void UnreadableCompletion(ILogger logger, int imageCount, double elapsedMs, bool hasRefusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "Scanned recipe from {ImageCount} image(s) in {ElapsedMs:F0} ms.")]
    private static partial void ScanCompleted(ILogger logger, int imageCount, double elapsedMs);
}

internal sealed record ChatCompletionsRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("messages")] IReadOnlyList<ChatMessage> Messages,
    [property: JsonPropertyName("response_format")] ChatResponseFormat ResponseFormat,
    [property: JsonPropertyName("max_completion_tokens")] int MaxCompletionTokens,
    [property: JsonPropertyName("reasoning_effort"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort);

internal sealed record ChatMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] JsonElement Content);

internal sealed record ChatContentPart(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("text"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Text,
    [property: JsonPropertyName("image_url"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ChatImageUrl? ImageUrl);

internal sealed record ChatImageUrl(
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("detail")] string Detail);

internal sealed record ChatResponseFormat(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("json_schema")] ChatJsonSchema JsonSchema);

internal sealed record ChatJsonSchema(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("strict")] bool Strict,
    [property: JsonPropertyName("schema")] JsonElement Schema);

internal sealed record SchemaProperty(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("enum"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string[]? Enum = null);

internal sealed record SchemaMultiType([property: JsonPropertyName("type")] string[] Type);

internal sealed record SchemaAnyOf([property: JsonPropertyName("anyOf")] SchemaProperty[] AnyOf);

internal sealed record SchemaArray(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("items")] JsonElement Items,
    [property: JsonPropertyName("description"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null);

internal sealed record SchemaObject(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("properties")] Dictionary<string, JsonElement> Properties,
    [property: JsonPropertyName("required")] string[] Required,
    [property: JsonPropertyName("additionalProperties")] bool AdditionalProperties);

internal sealed record ChatCompletionsResponse(
    [property: JsonPropertyName("choices")] IReadOnlyList<ChatChoice>? Choices);

internal sealed record ChatChoice(
    [property: JsonPropertyName("message")] ChatChoiceMessage? Message);

internal sealed record ChatChoiceMessage(
    [property: JsonPropertyName("content")] string? Content,
    [property: JsonPropertyName("refusal")] string? Refusal);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(List<ChatContentPart>))]
[JsonSerializable(typeof(ChatCompletionsRequest))]
[JsonSerializable(typeof(ChatCompletionsResponse))]
[JsonSerializable(typeof(RawScannedRecipe))]
[JsonSerializable(typeof(SchemaProperty))]
[JsonSerializable(typeof(SchemaMultiType))]
[JsonSerializable(typeof(SchemaAnyOf))]
[JsonSerializable(typeof(SchemaArray))]
[JsonSerializable(typeof(SchemaObject))]
internal sealed partial class AzureOpenAiJson : JsonSerializerContext;
