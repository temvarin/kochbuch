namespace Koch.App.Recipes;

public sealed record StepBlock(string? Text, IReadOnlyList<string>? Bullets);

/// <summary>Parses optional bullet lines inside a plain multi-line recipe step.</summary>
public static class StepFormat
{
    public static bool HasBullets(string step) =>
        step.Split('\n').Any(static line => TryStripBullet(line, out _));

    public static IReadOnlyList<StepBlock> Parse(string step)
    {
        if (!HasBullets(step))
            return step.Length == 0 ? [] : [new StepBlock(step, null)];

        var blocks = new List<StepBlock>();
        List<string>? bullets = null;

        foreach (var raw in step.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;

            if (TryStripBullet(line, out var item))
            {
                bullets ??= [];
                bullets.Add(item);
            }
            else
            {
                if (bullets is not null)
                {
                    blocks.Add(new StepBlock(null, bullets));
                    bullets = null;
                }
                blocks.Add(new StepBlock(line, null));
            }
        }

        if (bullets is not null)
            blocks.Add(new StepBlock(null, bullets));

        return blocks;
    }

    private static bool TryStripBullet(string line, out string item)
    {
        var trimmed = line.TrimStart();
        if (trimmed.Length >= 2 && trimmed[0] is '-' or '•' or '*' or '–' && char.IsWhiteSpace(trimmed[1]))
        {
            item = trimmed[2..].TrimStart();
            return item.Length > 0;
        }
        item = "";
        return false;
    }
}
