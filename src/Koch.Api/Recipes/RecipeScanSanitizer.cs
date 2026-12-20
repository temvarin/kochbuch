using System.Globalization;
using System.Text.RegularExpressions;
using Koch.Contracts;
using Koch.Domain.Kernel;
using Koch.Domain.Measures;
using Koch.Domain.Recipes;

namespace Koch.Api.Recipes;

internal sealed record RawScannedLine(string? Ingredient, decimal? Amount, string? Unit, string? Note);

internal sealed record RawScannedRecipe(
    bool Readable,
    string? Title,
    int? Servings,
    IReadOnlyList<RawScannedLine>? Lines,
    IReadOnlyList<string>? Steps,
    string? Notes);

internal static partial class RecipeScanSanitizer
{
    private static readonly Dictionary<string, Unit> UnitSynonyms = BuildUnitSynonyms();

    public static ScannedRecipeJson Sanitize(RawScannedRecipe raw)
    {
        if (!raw.Readable)
            throw new RecipeScanUnreadableException("No recipe could be read from the uploaded photo(s).");

        var title = Truncate(Text.OneLine(raw.Title), Recipe.MaxTitle);
        var servings = raw.Servings is > 0 and var count ? Math.Clamp(count, 1, Recipe.MaxServings) : 2;
        var lines = (raw.Lines ?? [])
            .Select(SanitizeLine)
            .Where(static line => line is not null)
            .Cast<LineJson>()
            .Take(Recipe.MaxLines)
            .ToList();
        var steps = (raw.Steps ?? [])
            .Select(SanitizeStep)
            .Where(static step => step.Length > 0)
            .Select(static step => Truncate(step, Recipe.MaxStep))
            .Take(Recipe.MaxSteps)
            .ToList();
        var notes = Truncate(Text.Block(raw.Notes), Recipe.MaxNotes);

        if (title.Length == 0 && lines.Count == 0 && steps.Count == 0)
            throw new RecipeScanUnreadableException("The uploaded photo(s) contained no recipe details.");

        return new ScannedRecipeJson(title, servings, lines, steps, notes);
    }

    private static LineJson? SanitizeLine(RawScannedLine? raw)
    {
        if (raw is null) return null;
        var ingredient = Truncate(Text.OneLine(raw.Ingredient), RecipeLine.MaxName);
        if (ingredient.Length == 0) return null;

        var note = Truncate(Text.OneLine(raw.Note), RecipeLine.MaxNote);
        var unitText = Text.OneLine(raw.Unit);

        QuantityJson? amount = null;
        if (raw.Amount is > 0)
        {
            var clamped = Math.Clamp(Math.Round(raw.Amount.Value, 3, MidpointRounding.AwayFromZero), 0.001m, Quantity.Max);
            if (unitText.Length == 0)
            {
                amount = new QuantityJson(clamped, Unit.Stueck.Code());
            }
            else if (TryMapUnit(unitText, out var mapped))
            {
                amount = new QuantityJson(clamped, mapped.Code());
            }
            else
            {
                note = PrependNote($"{clamped.ToString(CultureInfo.InvariantCulture)} {unitText}", note);
            }
        }
        else if (raw.Amount is null && unitText.Length > 0)
        {
            if (TryMapUnit(unitText, out var mapped))
                amount = new QuantityJson(1m, mapped.Code());
            else
                note = PrependNote(unitText, note);
        }

        return new LineJson(ingredient, amount, note);
    }

    internal static string SanitizeStep(string? raw)
    {
        var block = Text.Block(raw);
        if (block.Length == 0) return "";

        var lines = block
            .Split('\n')
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0)
            .ToList();
        if (lines.Count == 0) return "";

        var strippedOuter = OuterStepPrefix().Replace(lines[0], "").TrimStart();
        if (strippedOuter.Length > 0) lines[0] = strippedOuter;
        if (lines.Count == 1)
        {
            var strippedBullet = BulletOrNumberPrefix().Replace(lines[0], "").TrimStart();
            if (strippedBullet.Length > 0) lines[0] = strippedBullet;
            return lines[0];
        }

        for (var i = 1; i < lines.Count; i++)
        {
            var match = BulletOrNumberPrefix().Match(lines[i]);
            if (match.Success)
                lines[i] = $"- {lines[i][match.Length..].TrimStart()}";
        }

        return string.Join('\n', lines.Where(static line => line.Length > 0));
    }

    [GeneratedRegex(@"^(?:(?:Schritt|Шаг|Step)\s+\d+\s*[:.)\-–—]\s*|\d+\s*[.)]\s+)", RegexOptions.IgnoreCase)]
    private static partial Regex OuterStepPrefix();

    [GeneratedRegex(@"^(?:[•*–—-]\s+|\d+\s*[.)]\s+)")]
    private static partial Regex BulletOrNumberPrefix();

    internal static bool TryMapUnit(string rawUnit, out Unit unit)
    {
        var key = Text.OneLine(rawUnit).ToLowerInvariant();
        if (key.Length == 0)
        {
            unit = default;
            return false;
        }
        if (UnitSynonyms.TryGetValue(key, out unit)) return true;
        var trimmed = key.TrimEnd('.');
        return trimmed.Length > 0 && UnitSynonyms.TryGetValue(trimmed, out unit);
    }

    private static string PrependNote(string prefix, string existing)
    {
        var combined = existing.Length == 0 ? prefix : $"{prefix}, {existing}";
        return Truncate(Text.OneLine(combined), RecipeLine.MaxNote);
    }

    private static string Truncate(string value, int maxLength) =>
        value.Length <= maxLength ? value : value[..maxLength].TrimEnd();

    private static Dictionary<string, Unit> BuildUnitSynonyms()
    {
        var map = new Dictionary<string, Unit>(StringComparer.Ordinal);
        foreach (var unit in Units.InOrder)
            map[unit.Code().ToLowerInvariant()] = unit;

        Add(map, Unit.Gramm, "g", "gr", "gram", "grams", "gramm", "г", "гр");
        Add(map, Unit.Kilogramm, "kg", "kilogram", "kilograms", "kilogramm", "кг");
        Add(map, Unit.Milliliter, "ml", "milliliter", "millilitre", "milliliters", "millilitres", "мл");
        Add(map, Unit.Liter, "l", "liter", "litre", "liters", "litres", "л");
        Add(map, Unit.Teeloeffel, "tl", "teelöffel", "teeloeffel", "tsp", "teaspoon", "teaspoons", "ч. л", "ч.л", "ч л", "ч. л.");
        Add(map, Unit.Essloeffel, "el", "esslöffel", "essloeffel", "tbsp", "tablespoon", "tablespoons", "ст. л", "ст.л", "ст л", "ст. л.");
        Add(map, Unit.Stueck, "stück", "stueck", "stk", "st", "pc", "pcs", "piece", "pieces", "шт", "штук", "штука", "штуки");
        Add(map, Unit.Dose, "dose", "dosen", "can", "cans", "tin", "tins", "банка", "банки", "банок");
        Add(map, Unit.Bund, "bund", "bünde", "buende", "bunch", "bunches", "пучок", "пучка", "пучков");
        Add(map, Unit.Zehe, "zehe", "zehen", "clove", "cloves", "зубчик", "зубчика", "зубчиков", "зуб", "зубок");
        Add(map, Unit.Prise, "prise", "prisen", "pinch", "pinches", "щепотка", "щепотки", "щепоток");
        Add(map, Unit.Packung, "packung", "packungen", "pkg", "pack", "packs", "package", "packages", "pck", "упаковка", "упаковки", "упаковок", "пачка", "пачки", "пачек", "уп");
        Add(map, Unit.Scheibe, "scheibe", "scheiben", "slice", "slices", "ломтик", "ломтика", "ломтиков", "кусок", "куска", "кусков");
        Add(map, Unit.Glas, "glas", "gläser", "glaeser", "glass", "glasses", "cup", "cups", "стакан", "стакана", "стаканов", "ст");
        return map;
    }

    private static void Add(Dictionary<string, Unit> map, Unit unit, params string[] names)
    {
        foreach (var name in names) map[name] = unit;
    }
}
