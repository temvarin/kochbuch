using System.Text.Json;
using System.Text.Json.Serialization;

namespace Koch.Contracts;

/// <summary>The answer of <c>/api/recipes/status</c>: proves the gateway → API → Blob Storage path works.</summary>
public sealed record RecipesStatus(string User, bool Database);

public sealed record QuantityJson(decimal Value, string Unit);

public sealed record LineJson(string Ingredient, QuantityJson? Amount, string Note);

public sealed record RecipeJson(
    Guid Id, string Title, int Servings, IReadOnlyList<LineJson> Lines, IReadOnlyList<string> Steps, string Notes,
    Guid? Photo = null);

public sealed record RecipeChangesJson(IReadOnlyList<RecipeJson> Changed, IReadOnlyList<Guid> Removed,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RecipeJson>? Bases = null);

public sealed record SyncRequestJson(int Protocol, RecipeChangesJson Recipes)
{
    public const int CurrentProtocol = 5;
}

public sealed record SyncResponseJson(IReadOnlyList<RecipeJson> Recipes);

public static class RecipeScanLimits
{
    public const int MaxImages = 3;
    public const int MaxImageBytes = 4 * 1024 * 1024;
    public const int MaxTotalImageBytes = 10 * 1024 * 1024;
    public const long MaxRequestBytes = 16 * 1024 * 1024;

    public static bool IsAllowedMediaType(string? mediaType) =>
        string.Equals(mediaType, "image/jpeg", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, "image/png", StringComparison.OrdinalIgnoreCase)
        || string.Equals(mediaType, "image/webp", StringComparison.OrdinalIgnoreCase);
}

public sealed record ScanImageJson(string MediaType, string Base64Data);

public sealed record ScanRecipeRequestJson(IReadOnlyList<ScanImageJson> Images);

public sealed record ScannedRecipeJson(
    string Title, int Servings, IReadOnlyList<LineJson> Lines, IReadOnlyList<string> Steps, string Notes);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web,
    RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RecipesStatus))]
[JsonSerializable(typeof(SyncRequestJson))]
[JsonSerializable(typeof(SyncResponseJson))]
[JsonSerializable(typeof(ScanRecipeRequestJson))]
[JsonSerializable(typeof(ScannedRecipeJson))]
public sealed partial class RecipesJson : JsonSerializerContext;
