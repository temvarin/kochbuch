using Koch.Api.Recipes;
using Koch.App.Account;
using Koch.App.Recipes;
using Koch.App.Shell;
using Koch.Contracts;
using Koch.Domain.Measures;
using Koch.Domain.Recipes;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.Extensions.DependencyInjection;

namespace Koch.App.Tests;

/// <summary>AI recipe scanning on the New Recipe page: only for signed-in household members, never sets the dish photo.</summary>
public sealed class RecipeScanTests : AppTestContext
{
    private static readonly byte[] ValidJpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];
    private static readonly byte[] ValidPng = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 1];

    [Fact]
    public async Task Scan_card_is_shown_only_for_signed_in_members_on_new_recipe()
    {
        var page = Render<RecipeEdit>();
        Assert.Empty(page.FindAll("[data-testid=scan-card]"));

        // Signed out
        Server.User = null;
        await Sync.StartAsync();
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("[data-testid=scan-card]")));

        // Signed in, not a household member
        Server.User = new WhoAmI("stranger", "stranger@example.com", false);
        await Services.GetRequiredService<AccountService>().CheckAsync();
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("[data-testid=scan-card]")));

        // Signed in as household member
        Server.User = AppServer.Anna;
        await Services.GetRequiredService<AccountService>().CheckAsync();
        page.WaitForAssertion(() => Assert.NotNull(page.Find("[data-testid=scan-card]")));

        // Hidden when editing an existing recipe
        var existingId = Guid.NewGuid();
        Recipes.Save(new Recipe(existingId, "Kartoffelsuppe", 4, [], []));
        var edit = Render<RecipeEdit>(p => p.Add(x => x.Id, existingId));
        Assert.Empty(edit.FindAll("[data-testid=scan-card]"));
    }

    [Fact]
    public async Task Scanning_recipe_photos_fills_the_form_without_setting_the_dish_photo_and_saves()
    {
        Server.User = AppServer.Anna;
        await Sync.StartAsync();

        IReadOnlyList<ScanImage>? received = null;
        Server.OnScan = (images, _) =>
        {
            received = images;
            return Task.FromResult(new ScannedRecipeJson(
                "Käsespätzle",
                4,
                [
                    new("Mehl", new(400, "g"), ""),
                    new("Eier", new(4, "Stück"), ""),
                    new("Salz", null, "nach Geschmack"),
                ],
                ["Teig rühren.", "Mit Käse schichten."],
                "Aus Omas Kochbuch"));
        };

        var page = Render<RecipeEdit>();
        IRenderedComponent<InputFile> ScanInput() =>
            page.FindComponents<InputFile>().Single(c => c.Markup.Contains("scan-input", StringComparison.Ordinal));

        // Add photos one by one, remove one, add another, then trigger scan
        ScanInput().UploadFiles(InputFileContent.CreateFromBinary(ValidJpeg, "page1.jpg", contentType: "image/jpeg"));
        page.WaitForAssertion(() => Assert.Single(page.FindAll("[data-testid=scan-thumbs] li")));

        ScanInput().UploadFiles(InputFileContent.CreateFromBinary(ValidWebP(), "discard.webp", contentType: "image/webp"));
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("[data-testid=scan-thumbs] li").Count));

        page.FindAll("[data-testid=scan-remove]")[1].Click();
        Assert.Single(page.FindAll("[data-testid=scan-thumbs] li"));

        ScanInput().UploadFiles(InputFileContent.CreateFromBinary(ValidPng, "page2.png", contentType: "image/png"));
        page.WaitForAssertion(() => Assert.Equal(2, page.FindAll("[data-testid=scan-thumbs] li").Count));
        Assert.Null(received); // Nothing sent until the user clicks scan

        page.Find("[data-testid=scan-run]").Click();

        page.WaitForAssertion(() => Assert.Contains("Ausgefüllt", page.Find("[data-testid=scan-status]").TextContent));
        Assert.Empty(page.FindAll("[data-testid=scan-thumbs]"));
        Assert.Equal(2, received!.Count);
        Assert.Equal(["image/jpeg", "image/png"], received.Select(i => i.MediaType));

        Assert.Equal("Käsespätzle", page.Find("[data-testid=title]").GetAttribute("value"));
        Assert.Equal("4", page.Find("[data-testid=servings]").GetAttribute("value"));
        Assert.Equal(3, page.FindAll("[data-testid=lines] .line").Count);
        Assert.Equal(3, page.FindAll("[data-testid=step]").Count); // 2 steps + 1 trailing empty

        page.Find("[data-testid=save]").Click();
        await WaitFor(() => Sync.HasUnsyncedChanges);
        AfterSave();

        await WaitFor(() => !Sync.HasUnsyncedChanges);
        var saved = Assert.Single((await Server.BookAsync()).Recipes);
        Assert.Equal("Käsespätzle", saved.Title);
        Assert.Null(saved.Photo);
        Assert.Equal(3, saved.Lines.Count);
        Assert.Equal(new Quantity(400, Unit.Gramm), saved.Lines[0].Amount);
        Assert.Equal(["Teig rühren.", "Mit Käse schichten."], saved.Steps);
        Assert.Equal("Aus Omas Kochbuch", saved.Notes);
    }

    [Fact]
    public async Task Scan_errors_and_expired_sessions_are_shown_in_the_chosen_language()
    {
        Server.User = AppServer.Anna;
        await Sync.StartAsync();

        var page = Render<RecipeEdit>();
        IRenderedComponent<InputFile> ScanInput() =>
            page.FindComponents<InputFile>().Single(c => c.Markup.Contains("scan-input", StringComparison.Ordinal));

        // More than 10 photos
        ScanInput().UploadFiles(
            Enumerable.Range(1, RecipeScanLimits.MaxImages + 1)
                .Select(i => InputFileContent.CreateFromBinary(ValidJpeg, $"{i}.jpg", contentType: "image/jpeg"))
                .ToArray());
        page.WaitForAssertion(() => Assert.Contains($"höchstens {RecipeScanLimits.MaxImages} Fotos", page.Find("[data-testid=scan-error]").TextContent));

        // Stage one photo to exercise server-side error flows
        ScanInput().UploadFiles(InputFileContent.CreateFromBinary(ValidJpeg, "cat.jpg", contentType: "image/jpeg"));
        page.WaitForAssertion(() => Assert.Single(page.FindAll("[data-testid=scan-thumbs] li")));

        // 422 Unreadable in German
        Server.OnScan = (_, _) => throw new RecipeScanUnreadableException("Not a recipe.");
        page.Find("[data-testid=scan-run]").Click();
        page.WaitForAssertion(() => Assert.Contains("kein Rezept", page.Find("[data-testid=scan-error]").TextContent));

        // Switch to Russian -> 503 Unavailable
        Services.GetRequiredService<UnitNames>().Choose(UnitLanguage.Russian);
        Server.OnScan = (_, _) => throw new RecipeScanUnavailableException("Upstream error.");
        page.Find("[data-testid=scan-run]").Click();
        page.WaitForAssertion(() => Assert.Contains("Без подключения", page.Find("[data-testid=scan-error]").TextContent));

        // Offline
        Server.Offline = true;
        page.Find("[data-testid=scan-run]").Click();
        page.WaitForAssertion(() => Assert.Contains("Без подключения", page.Find("[data-testid=scan-error]").TextContent));

        // Expired session (401)
        Server.Offline = false;
        Server.User = null;
        page.Find("[data-testid=scan-run]").Click();
        await WaitFor(() => Services.GetRequiredService<AccountService>().Status == AccountStatus.SignedOut);
        page.WaitForAssertion(() => Assert.Empty(page.FindAll("[data-testid=scan-card]")));
    }

    [Fact]
    public void Structured_bullet_steps_render_in_recipe_view_and_cook_mode_with_ingredient_chips()
    {
        var id = Guid.NewGuid();
        var recipe = new Recipe(
            id,
            "Lasagne",
            4,
            [
                new RecipeLine("Butter", new Quantity(50, Unit.Gramm)),
                new RecipeLine("Mehl", new Quantity(50, Unit.Gramm)),
                new RecipeLine("Milch", new Quantity(500, Unit.Milliliter)),
            ],
            ["Sauce Béchamel zubereiten:\n- Butter schmelzen.\n- Mehl einrühren.\n- Milch zugießen."]);
        Recipes.Save(recipe);

        var view = Render<RecipeView>(p => p.Add(x => x.Id, id));
        Assert.Equal("Sauce Béchamel zubereiten:", view.Find(".steps .step-lead").TextContent);
        Assert.Equal(
            ["Butter schmelzen.", "Mehl einrühren.", "Milch zugießen."],
            view.FindAll(".steps .step-bullets li").Select(static li => li.TextContent));

        var cook = Render<CookMode>(p => p.Add(x => x.Id, id));
        var stepText = cook.Find("[data-testid=step-text]");
        Assert.Contains("structured", stepText.ClassList);
        Assert.Equal("Sauce Béchamel zubereiten:", stepText.QuerySelector(".step-lead")!.TextContent);
        Assert.Equal(3, stepText.QuerySelectorAll(".step-bullets li").Length);
        Assert.Equal(
            ["50 g Butter", "50 g Mehl", "500 ml Milch"],
            cook.FindAll("[data-testid=needed] li").Select(static li => li.TextContent.Trim()));
    }

    private static byte[] ValidWebP() => [0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50];

    private static async Task WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 200 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}
