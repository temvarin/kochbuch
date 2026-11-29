using Azure.Core;
using Azure.Identity;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using Azure.Storage.Blobs;
using Koch.Api;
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

builder.Services.AddSingleton(sp =>
{
    var config = sp.GetRequiredService<IConfiguration>();
    if (config["Storage:BlobServiceUri"] is { Length: > 0 } uri)
    {
        TokenCredential credential = config["AZURE_CLIENT_ID"] is { Length: > 0 } clientId
            ? new ManagedIdentityCredential(ManagedIdentityId.FromUserAssignedClientId(clientId))
            : new DefaultAzureCredential();
        return new DocumentContainer(new BlobServiceClient(new Uri(uri), credential).GetBlobContainerClient("documents"));
    }
    if (config["Storage:ConnectionString"] is { Length: > 0 } cs)
        return new DocumentContainer(new BlobServiceClient(cs).GetBlobContainerClient("documents"));
    if (builder.Environment.IsDevelopment())
        return new DocumentContainer(null);
    throw new InvalidOperationException("The configuration value Storage:BlobServiceUri is missing.");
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
api.MapPost("/shopping/sync", Koch.Api.Shopping.SyncEndpoint.Handle);

app.Run();

internal sealed record DocumentContainer(BlobContainerClient? Client);
