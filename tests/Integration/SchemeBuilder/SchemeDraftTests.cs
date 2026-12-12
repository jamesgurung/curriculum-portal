using CurriculumPortal.Tests.Infrastructure;
using static Microsoft.Playwright.Assertions;

namespace CurriculumPortal.Tests.Integration.SchemeBuilder;

[Trait("Category", "Integration")]
[Trait("Feature", "SchemeBuilder")]
[Trait("Infrastructure", "Browser")]
public sealed class SchemeDraftTests(BrowserFixture chromium, BrowserAppFactory factory) : IClassFixture<BrowserAppFactory>, IDisposable
{
  public void Dispose() => factory.EndCase();

  [Fact]
  public async Task Edit_AdminSession_RequiresCookieAndMatchingAntiforgeryToken()
  {
    var scenario = await CourseEditorScenario.CreateAsync(factory, "csrf");
    await using var context = await chromium.OpenContextAsync(factory, Roles.Admin);
    var page = await context.NewPageAsync();
    var asset = page.WaitForResponseAsync("**/js/scheme-builder.js*");
    Assert.Equal(200, (await page.GotoAsync(scenario.UnitPath)).Status);
    Assert.Equal(200, (await asset).Status);
    var cookies = await context.CookiesAsync();
    Assert.Contains(cookies, cookie => cookie.Name == ".AspNetCore.Cookies" && cookie.Secure && cookie.HttpOnly);
    Assert.Contains(cookies, cookie => cookie.Name.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal) && cookie.HttpOnly);

    var token = await page.Locator("#csrf input").InputValueAsync();
    Assert.Equal(400, await UpdateAsync(""));
    Assert.Equal("First unit", (await scenario.ReadUnitAsync()).Title);
    Assert.Equal(204, await UpdateAsync(token));
    Assert.Equal("Equations", (await scenario.ReadUnitAsync()).Title);
    await context.ClearCookiesAsync();
    Assert.Equal(401, await UpdateAsync(token));

    Task<int> UpdateAsync(string csrf) => page.EvaluateAsync<int>("""
      async token => (await fetch(location.pathname + '/rename', {
        method: 'PUT', headers: { 'Content-Type': 'application/json', 'X-CSRF-TOKEN': token },
        body: JSON.stringify({ value: 'Equations' })
      })).status
      """, csrf);
  }

  [Fact]
  public async Task Save_AdminEditsAndClearsDraft_ReloadDisplaysNormalisedText()
  {
    await using var context = await chromium.OpenContextAsync(factory, Roles.Admin);
    var page = await context.NewPageAsync();
    Assert.Equal(200, (await page.GotoAsync($"/courses/algebra/{AppFactory.UnitId}/build#scheme")).Status);
    var content = page.Locator("#scheme-builder-content");
    await page.GetByTitle("Edit", new() { Exact = true }).ClickAsync();
    await content.FillAsync("First draft");
    await page.GetByTitle("Save changes").ClickAsync();
    await page.GetByTitle("Edit", new() { Exact = true }).ClickAsync();
    await content.FillAsync("  Introduce equations  ");
    await page.GetByTitle("Save changes").ClickAsync();
    await page.ReloadAsync();

    await Expect(content).ToHaveTextAsync("Introduce equations");
    await Expect(content).ToHaveAttributeAsync("contenteditable", "false");
    await Expect(page.Locator("#scheme-builder-empty")).ToBeHiddenAsync();

    await page.GetByTitle("Edit", new() { Exact = true }).ClickAsync();
    await content.FillAsync("   ");
    await page.GetByTitle("Save changes").ClickAsync();
    await page.ReloadAsync();

    await Expect(content).ToHaveTextAsync("");
    await Expect(content).ToHaveAttributeAsync("contenteditable", "false");
    await Expect(page.Locator("#scheme-builder-empty")).ToBeVisibleAsync();
  }
}
