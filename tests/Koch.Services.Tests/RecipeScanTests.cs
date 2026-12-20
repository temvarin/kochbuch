using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using Koch.Api;
using Koch.Api.Recipes;
using Koch.Api.Storage;
using Koch.Contracts;
using Koch.Domain.Recipes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Koch.Services.Tests;

public sealed class RecipeScanTests(WebApplicationFactory<GatewayUser> factory) : IClassFixture<WebApplicationFactory<GatewayUser>>
{
    private static readonly byte[] ValidJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10];
    private static readonly byte[] ValidPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x00];
    private static readonly byte[] ValidWebP = [0x52, 0x49, 0x46, 0x46, 0x00, 0x00, 0x00, 0x00, 0x57, 0x45, 0x42, 0x50];

    private sealed class StubScanner(Func<IReadOnlyList<ScanImage>, CancellationToken, Task<ScannedRecipeJson>> handler) : IRecipeScanner
    {
        public Task<ScannedRecipeJson> ScanAsync(IReadOnlyList<ScanImage> images, CancellationToken cancellationToken = default) =>
            handler(images, cancellationToken);
    }

    private sealed class StubCredential(Func<TokenRequestContext, AccessToken> getToken) : TokenCredential
    {
        public override AccessToken GetToken(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            getToken(requestContext);

        public override ValueTask<AccessToken> GetTokenAsync(TokenRequestContext requestContext, CancellationToken cancellationToken) =>
            ValueTask.FromResult(getToken(requestContext));
    }

    private sealed class StubHttpFactory(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new StubHandler(handler));

        private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler) : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
                handler(request);
        }
    }

    private HttpClient CreateClient(IRecipeScanner scanner) => factory.WithWebHostBuilder(host =>
    {
        host.ConfigureTestServices(services =>
        {
            services.AddKeyedSingleton<IDocumentRows>("recipes", new MemoryDocumentRows());
            services.AddKeyedSingleton<IDocumentRows>("shopping", new MemoryDocumentRows());
            services.AddSingleton(scanner);
        });
    }).CreateClient();

    private static async Task<HttpResponseMessage> PostScan(HttpClient client, HttpContent content, bool forwarded = true)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/recipes/scan", UriKind.Relative)) { Content = content };
        if (forwarded) request.Headers.Add(ForwardedUser.Header, "member-1");
        return await client.SendAsync(request);
    }

    [Fact]
    public async Task Endpoint_refuses_unforwarded_non_json_and_invalid_image_requests()
    {
        var client = CreateClient(new StubScanner((_, _) => throw new InvalidOperationException("Should not be called.")));
        var validRequest = new ScanRecipeRequestJson([new("image/jpeg", Convert.ToBase64String(ValidJpeg))]);

        Assert.Equal(HttpStatusCode.Unauthorized,
            (await PostScan(client, JsonContent.Create(validRequest, RecipesJson.Default.ScanRecipeRequestJson), forwarded: false)).StatusCode);

        Assert.Equal(HttpStatusCode.UnsupportedMediaType,
            (await PostScan(client, new FormUrlEncodedContent([new("a", "b")]))).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostScan(client, new StringContent("{ bad json", Encoding.UTF8, "application/json"))).StatusCode);

        // 0 images
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostScan(client, JsonContent.Create(new ScanRecipeRequestJson([]), RecipesJson.Default.ScanRecipeRequestJson))).StatusCode);

        // 11 images (> MaxImages)
        var tooManyImages = new ScanRecipeRequestJson(
            Enumerable.Repeat(new ScanImageJson("image/jpeg", Convert.ToBase64String(ValidJpeg)), RecipeScanLimits.MaxImages + 1).ToList());
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostScan(client, JsonContent.Create(tooManyImages, RecipesJson.Default.ScanRecipeRequestJson))).StatusCode);

        // Unsupported MIME type
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostScan(client, JsonContent.Create(new ScanRecipeRequestJson([new("image/gif", Convert.ToBase64String(ValidJpeg))]), RecipesJson.Default.ScanRecipeRequestJson))).StatusCode);

        // Invalid base64
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostScan(client, JsonContent.Create(new ScanRecipeRequestJson([new("image/jpeg", "not!base64")]), RecipesJson.Default.ScanRecipeRequestJson))).StatusCode);

        // Mismatched magic bytes (PNG bytes labeled as JPEG)
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostScan(client, JsonContent.Create(new ScanRecipeRequestJson([new("image/jpeg", Convert.ToBase64String(ValidPng))]), RecipesJson.Default.ScanRecipeRequestJson))).StatusCode);

        // Oversize image (> MaxImageBytes)
        var tooBig = new byte[RecipeScanLimits.MaxImageBytes + 1];
        ValidJpeg.CopyTo(tooBig, 0);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostScan(client, JsonContent.Create(new ScanRecipeRequestJson([new("image/jpeg", Convert.ToBase64String(tooBig))]), RecipesJson.Default.ScanRecipeRequestJson))).StatusCode);
    }

    [Fact]
    public async Task Endpoint_returns_422_when_unreadable_503_when_unavailable_and_200_for_valid_images()
    {
        var unreadableClient = CreateClient(new StubScanner((_, _) => throw new RecipeScanUnreadableException("No recipe.")));
        var req = new ScanRecipeRequestJson([
            new("image/jpeg", Convert.ToBase64String(ValidJpeg)),
            new("image/png", Convert.ToBase64String(ValidPng)),
            new("image/webp", Convert.ToBase64String(ValidWebP)),
        ]);

        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await PostScan(unreadableClient, JsonContent.Create(req, RecipesJson.Default.ScanRecipeRequestJson))).StatusCode);

        var unavailableClient = CreateClient(new StubScanner((_, _) => throw new RecipeScanUnavailableException("Down.")));
        Assert.Equal(HttpStatusCode.ServiceUnavailable,
            (await PostScan(unavailableClient, JsonContent.Create(req, RecipesJson.Default.ScanRecipeRequestJson))).StatusCode);

        IReadOnlyList<ScanImage>? received = null;
        var expected = new ScannedRecipeJson("Борщ", 4, [new("свёкла", new(500, "g"), "свежая")], ["Сварить бульон."], "");
        var okClient = CreateClient(new StubScanner((imgs, _) =>
        {
            received = imgs;
            return Task.FromResult(expected);
        }));

        var ok = await PostScan(okClient, JsonContent.Create(req, RecipesJson.Default.ScanRecipeRequestJson));
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(3, received!.Count);
        Assert.Equal(["image/jpeg", "image/png", "image/webp"], received.Select(i => i.MediaType));
        var body = await ok.Content.ReadFromJsonAsync(RecipesJson.Default.ScannedRecipeJson);
        Assert.NotNull(body);
        Assert.Equal(expected.Title, body.Title);
        Assert.Equal(expected.Servings, body.Servings);
        Assert.Equal(expected.Lines, body.Lines);
        Assert.Equal(expected.Steps, body.Steps);
        Assert.Equal(expected.Notes, body.Notes);
    }

    [Fact]
    public void Sanitizer_maps_units_preserves_original_language_clamps_bounds_and_produces_valid_domain_recipe()
    {
        var raw = new RawScannedRecipe(
            Readable: true,
            Title: "  " + new string('А', 140) + "  ",
            Servings: 200,
            Lines:
            [
                new("свёкла", 500m, "г", "молодая"),
                new("вода", 1.5m, "стакана", null),
                new("масло", 2m, "ст. л.", null),
                new("соль", null, "щепотка", null),
                new("лук", 2m, null, null),
                new("зелень", 1m, "пучок", null),
                new("перец", null, null, "по вкусу"),
                new("сыр", 2m, "горсти", "тёртый"),
                new("   ", 1m, "g", null),
            ],
            Steps: ["", "  Шаг 1.  ", new string('Б', 2500)],
            Notes: "  Заметка  ");

        var sanitized = RecipeScanSanitizer.Sanitize(raw);

        Assert.Equal(Recipe.MaxTitle, sanitized.Title.Length);
        Assert.Equal(Recipe.MaxServings, sanitized.Servings);
        Assert.Equal(8, sanitized.Lines.Count);
        Assert.Equal(new QuantityJson(500m, "g"), sanitized.Lines[0].Amount);
        Assert.Equal(new QuantityJson(1.5m, "Glas"), sanitized.Lines[1].Amount);
        Assert.Equal(new QuantityJson(2m, "EL"), sanitized.Lines[2].Amount);
        Assert.Equal(new QuantityJson(1m, "Prise"), sanitized.Lines[3].Amount);
        Assert.Equal(new QuantityJson(2m, "Stück"), sanitized.Lines[4].Amount);
        Assert.Equal(new QuantityJson(1m, "Bund"), sanitized.Lines[5].Amount);
        Assert.Null(sanitized.Lines[6].Amount);
        Assert.Equal("по вкусу", sanitized.Lines[6].Note);
        Assert.Null(sanitized.Lines[7].Amount);
        Assert.Equal("2 горсти, тёртый", sanitized.Lines[7].Note);
        Assert.Equal(2, sanitized.Steps.Count);
        Assert.Equal(Recipe.MaxStep, sanitized.Steps[1].Length);
        Assert.Equal("Заметка", sanitized.Notes);

        // Must satisfy every Koch.Domain Recipe invariant.
        var domain = new RecipeJson(Guid.NewGuid(), sanitized.Title, sanitized.Servings, sanitized.Lines, sanitized.Steps, sanitized.Notes).ToDomain();
        Assert.Equal(sanitized.Title, domain.Title);
    }

    [Fact]
    public void Sanitizer_normalizes_structured_bullet_steps_and_strips_outer_numbering()
    {
        var raw = new RawScannedRecipe(
            Readable: true,
            Title: "Lasagne",
            Servings: 4,
            Lines: [new("Butter", 50m, "g", null)],
            Steps:
            [
                "1. Sauce Béchamel zubereiten:\n• Butter schmelzen.\n* Mehl einrühren.\n1. Milch nach und nach zugießen.",
                "Schritt 2: Zwiebeln anbraten.",
                "- Ofen auf 180 °C vorheizen.",
                "2) Schichten und backen.\n– Sauce verteilen.\n— Käse darüber streuen.",
            ],
            Notes: "");

        var sanitized = RecipeScanSanitizer.Sanitize(raw);

        Assert.Equal(
        [
            "Sauce Béchamel zubereiten:\n- Butter schmelzen.\n- Mehl einrühren.\n- Milch nach und nach zugießen.",
            "Zwiebeln anbraten.",
            "Ofen auf 180 °C vorheizen.",
            "Schichten und backen.\n- Sauce verteilen.\n- Käse darüber streuen.",
        ],
        sanitized.Steps);
    }

    [Fact]
    public void Sanitizer_rejects_unreadable_or_empty_recipes()
    {
        Assert.Throws<RecipeScanUnreadableException>(() =>
            RecipeScanSanitizer.Sanitize(new RawScannedRecipe(false, "Title", 2, [], [], "")));
        Assert.Throws<RecipeScanUnreadableException>(() =>
            RecipeScanSanitizer.Sanitize(new RawScannedRecipe(true, "  ", null, [], ["  "], "")));
    }

    [Fact]
    public async Task Azure_openai_scanner_sends_v1_request_with_bearer_token_and_handles_responses()
    {
        string? capturedBody = null;
        string? capturedAuth = null;
        Uri? capturedUri = null;
        string[]? capturedScopes = null;
        HttpStatusCode status = HttpStatusCode.OK;
        string responseJson = """
            {"choices":[{"message":{"content":"{\"readable\":true,\"title\":\"Kartoffelsuppe\",\"servings\":4,\"lines\":[{\"ingredient\":\"Kartoffeln\",\"amount\":500,\"unit\":\"g\",\"note\":\"festkochend\"}],\"steps\":[\"Kochen.\"],\"notes\":\"\"}"}}]}
            """;

        var credential = new StubCredential(ctx =>
        {
            capturedScopes = ctx.Scopes;
            return new AccessToken("test-token", DateTimeOffset.UtcNow.AddHours(1));
        });
        var httpFactory = new StubHttpFactory(async req =>
        {
            capturedUri = req.RequestUri;
            capturedAuth = req.Headers.Authorization?.ToString();
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(status) { Content = new StringContent(responseJson, Encoding.UTF8, "application/json") };
        });

        var scanner = new AzureOpenAiRecipeScanner(
            httpFactory,
            credential,
            new AzureOpenAiOptions(new Uri("https://ai-kochbuch.cognitiveservices.azure.com"), "recipe-scan", ""),
            NullLogger<AzureOpenAiRecipeScanner>.Instance);

        var result = await scanner.ScanAsync([new ScanImage("image/jpeg", ValidJpeg), new ScanImage("image/png", ValidPng)]);

        Assert.Equal(["https://cognitiveservices.azure.com/.default"], capturedScopes!);
        Assert.Equal("https://ai-kochbuch.cognitiveservices.azure.com/openai/v1/chat/completions", capturedUri!.ToString());
        Assert.Equal("Bearer test-token", capturedAuth);
        Assert.Equal("Kartoffelsuppe", result.Title);
        Assert.Equal(4, result.Servings);
        Assert.Single(result.Lines);

        using var doc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("recipe-scan", doc.RootElement.GetProperty("model").GetString());
        Assert.False(doc.RootElement.TryGetProperty("temperature", out _));
        Assert.False(doc.RootElement.TryGetProperty("reasoning_effort", out _));
        var schema = doc.RootElement.GetProperty("response_format").GetProperty("json_schema");
        Assert.True(schema.GetProperty("strict").GetBoolean());
        Assert.Contains("4 to 8", schema.GetProperty("schema").GetProperty("properties").GetProperty("steps").GetProperty("description").GetString());
        var systemText = doc.RootElement.GetProperty("messages")[0].GetProperty("content").GetString();
        Assert.Contains("1 to 10", systemText);
        Assert.Contains("4 to 8", systemText);
        var userContent = doc.RootElement.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal(3, userContent.GetArrayLength());

        // Reasoning effort included when configured
        var reasoningScanner = new AzureOpenAiRecipeScanner(
            httpFactory,
            credential,
            new AzureOpenAiOptions(new Uri("https://ai-kochbuch.cognitiveservices.azure.com/"), "recipe-scan", "low"),
            NullLogger<AzureOpenAiRecipeScanner>.Instance);
        await reasoningScanner.ScanAsync([new ScanImage("image/jpeg", ValidJpeg)]);
        using var reasoningDoc = JsonDocument.Parse(capturedBody!);
        Assert.Equal("low", reasoningDoc.RootElement.GetProperty("reasoning_effort").GetString());

        // Refusal -> RecipeScanUnreadableException
        responseJson = """{"choices":[{"message":{"content":null,"refusal":"No recipe"}}]}""";
        await Assert.ThrowsAsync<RecipeScanUnreadableException>(() => scanner.ScanAsync([new ScanImage("image/jpeg", ValidJpeg)]));

        // readable: false -> RecipeScanUnreadableException
        responseJson = """{"choices":[{"message":{"content":"{\"readable\":false,\"title\":\"\",\"servings\":null,\"lines\":[],\"steps\":[],\"notes\":\"\"}"}}]}""";
        await Assert.ThrowsAsync<RecipeScanUnreadableException>(() => scanner.ScanAsync([new ScanImage("image/jpeg", ValidJpeg)]));

        // 429 -> RecipeScanUnavailableException
        status = HttpStatusCode.TooManyRequests;
        responseJson = "{}";
        await Assert.ThrowsAsync<RecipeScanUnavailableException>(() => scanner.ScanAsync([new ScanImage("image/jpeg", ValidJpeg)]));

        // Credential failure -> RecipeScanUnavailableException
        var failingAuthScanner = new AzureOpenAiRecipeScanner(
            httpFactory,
            new StubCredential(_ => throw new AuthenticationFailedException("No MI")),
            new AzureOpenAiOptions(new Uri("https://ai-kochbuch.cognitiveservices.azure.com"), "recipe-scan", null),
            NullLogger<AzureOpenAiRecipeScanner>.Instance);
        await Assert.ThrowsAsync<RecipeScanUnavailableException>(() => failingAuthScanner.ScanAsync([new ScanImage("image/jpeg", ValidJpeg)]));
    }
}
