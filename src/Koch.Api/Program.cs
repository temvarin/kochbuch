using Azure.Core;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Azure.Storage.Blobs;
using Koch.Api;
using Koch.Api.Recipes;
using Koch.Api.Storage;
using Koch.Contracts;
using OpenTelemetry.Instrumentation.AspNetCore;
using OpenTelemetry.Resources;

var builder = WebApplication.CreateBuilder(args);

if (builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"] is { Length: > 0 })
{
    builder.Services.AddOpenTelemetry()
        .UseAzureMonitor(options => (options.SamplingRatio, options.TracesPerSecond) = (1F, null))
        .ConfigureResource(resource => resource.AddService("kochbuch-api"));
    builder.Services.Configure<AspNetCoreTraceInstrumentationOptions>(options =>
        options.Filter = context => !context.Request.Path.StartsWithSegments("/healthz"));
}

builder.Services.AddGatewayUser();
builder.Services.AddHealthChecks();

static TokenCredential CreateCredential(IConfiguration config) =>
    config["AZURE_CLIENT_ID"] is { Length: > 0 } clientId
        ? new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId))
        : new DefaultAzureCredential();

builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    if (config["Storage:BlobServiceUri"] is { Length: > 0 } uri)
        return new DocumentContainer(new BlobServiceClient(new Uri(uri), CreateCredential(config)).GetBlobContainerClient("documents"));
    if (config["Storage:ConnectionString"] is { Length: > 0 } cs)
        return new DocumentContainer(new BlobServiceClient(cs).GetBlobContainerClient("documents"));
    if (builder.Environment.IsDevelopment())
        return new DocumentContainer(null);
    throw new InvalidOperationException("The configuration value Storage:BlobServiceUri is missing.");
});

builder.Services.AddHttpClient(AzureOpenAiRecipeScanner.ClientName, client => client.Timeout = TimeSpan.FromSeconds(60));
builder.Services.AddSingleton<IRecipeScanner>(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    var endpoint = config["Ai:Endpoint"];
    var deployment = config["Ai:Deployment"];
    if (endpoint is { Length: > 0 } && deployment is { Length: > 0 })
    {
        return new AzureOpenAiRecipeScanner(
            sp.GetRequiredService<IHttpClientFactory>(),
            CreateCredential(config),
            new AzureOpenAiOptions(new Uri(endpoint), deployment, config["Ai:ReasoningEffort"]),
            sp.GetRequiredService<ILogger<AzureOpenAiRecipeScanner>>());
    }
    if (builder.Environment.IsDevelopment())
        return new UnconfiguredRecipeScanner();
    throw new InvalidOperationException("The configuration values Ai:Endpoint and Ai:Deployment are missing.");
});

IDocumentRows CreateStore(IServiceProvider sp, string name) =>
    sp.GetRequiredService<DocumentContainer>().Client is { } container
        ? new BlobDocumentRows(container, $"{name}.json", sp.GetRequiredService<ILogger<BlobDocumentRows>>())
        : new FileDocumentRows(Path.Combine(builder.Environment.ContentRootPath, ".dev-data", $"{name}.json"));

builder.Services.AddKeyedSingleton("recipes", (sp, _) => CreateStore(sp, "recipes"));
builder.Services.AddKeyedSingleton("shopping", (sp, _) => CreateStore(sp, "shopping"));
builder.Services.AddHostedService<StorageWarmup>();

var app = builder.Build();

app.UseAuthentication();
app.UseAuthorization();
app.MapHealthChecks("/healthz");

var api = app.MapGroup("").RequireAuthorization();
api.MapGet("/recipes/status", async (
    HttpContext context,
    [FromKeyedServices("recipes")] IDocumentRows rows,
    CancellationToken cancellationToken) =>
    Results.Json(new RecipesStatus(context.User.UserId(), await rows.CanReadAsync(cancellationToken)), RecipesJson.Default.RecipesStatus));
api.MapPost("/recipes/sync", Koch.Api.Recipes.SyncEndpoint.Handle);
api.MapPost("/recipes/scan", Koch.Api.Recipes.ScanEndpoint.Handle);
api.MapPost("/shopping/sync", Koch.Api.Shopping.SyncEndpoint.Handle);

app.Run();

internal sealed record DocumentContainer(BlobContainerClient? Client);
