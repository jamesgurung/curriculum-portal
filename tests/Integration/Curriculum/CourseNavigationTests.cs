using CurriculumPortal.Tests.Infrastructure;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CurriculumPortal.Tests.Integration.Curriculum;

[Trait("Category", "Integration")]
[Trait("Feature", "Curriculum")]
[Trait("Infrastructure", "Browser")]
public sealed class CourseNavigationTests(BrowserFixture chromium, BrowserAppFactory factory) : IClassFixture<BrowserAppFactory>, IDisposable
{
  public void Dispose() => factory.EndCase();

  private const string CoursePath = "/courses/algebra";
  private const string UnitPath = CoursePath + "/" + AppFactory.UnitId;

  [Fact]
  public async Task Navigate_AnonymousVisitorFollowsCurriculumLinks_MatchesServerRenderedDetail()
  {
    const string startPath = "/courses?tag=c+d&tag=x%26z&next=%2F";
    await using var serverContext = await chromium.OpenContextAsync(factory, javaScriptEnabled: false);
    var direct = await serverContext.NewPageAsync();

    await using var context = await chromium.OpenContextAsync(factory);
    var page = await context.NewPageAsync();
    Assert.Equal(200, (await page.GotoAsync(startPath)).Status);
    await page.Locator("#course-detail.is-empty").WaitForAsync(new() { State = WaitForSelectorState.Attached });
    Assert.Equal("/login?path=" + Uri.EscapeDataString(startPath), await page.Locator(".auth-actions a").GetAttributeAsync("href"));
    await page.EvaluateAsync("() => { window.initialDocument = document; }");
    await page.Locator($"#course-list a[href='{CoursePath}']").ClickAsync();
    await AssertDetailAsync(CoursePath, "#course-detail");
    await page.Locator($"#course-detail a[href='{UnitPath}']").ClickAsync();
    await AssertDetailAsync(UnitPath, "#unit-detail");

    await page.GoBackAsync();
    await Expect(page).ToHaveURLAsync(CoursePath);
    await Expect(page.Locator("#course-detail.active")).ToBeVisibleAsync();
    await page.GoBackAsync();
    await Expect(page).ToHaveURLAsync(startPath);
    await Expect(page.Locator("#course-list")).ToBeVisibleAsync();

    async Task AssertDetailAsync(string path, string detail)
    {
      Assert.Equal(200, (await direct.GotoAsync(path)).Status);
      await Expect(page).ToHaveURLAsync(path);
      await Expect(direct.Locator(detail)).ToBeVisibleAsync();
      await Expect(page.Locator(detail)).ToBeVisibleAsync();
      Assert.True(await page.EvaluateAsync<bool>("document === window.initialDocument"));
      Assert.Equal(await direct.TitleAsync(), await page.TitleAsync());
      Assert.Equal(await direct.Locator("link[rel=canonical]").GetAttributeAsync("href"), await page.Locator("link[rel=canonical]").GetAttributeAsync("href"));
      Assert.Equal(await direct.Locator(detail).AriaSnapshotAsync(), await page.Locator(detail).AriaSnapshotAsync());
      var login = "/login?path=" + Uri.EscapeDataString(path);
      Assert.Equal(login, await page.Locator(".auth-actions a").GetAttributeAsync("href"));
      Assert.Equal(login, await page.Locator(".nav-menu-panel a").GetAttributeAsync("href"));
      Assert.Equal(login, await direct.Locator(".nav-menu-panel a").GetAttributeAsync("href"));
    }
  }

  [Theory]
  [InlineData(1280)]
  [InlineData(390)]
  public async Task Logout_TeacherUsesNavigationButton_EndsSession(int width)
  {
    await using var context = await chromium.OpenContextAsync(factory, Roles.Teacher);
    var page = await context.NewPageAsync();
    await page.SetViewportSizeAsync(width, 768);
    await page.GotoAsync("/courses");
    if (width == 390) await page.Locator(".nav-menu-toggle").ClickAsync();

    await page.GetByRole(AriaRole.Button, new() { Name = "Sign Out" }).ClickAsync();

    await Expect(page.Locator(".auth-actions a")).ToHaveTextAsync("Sign In");
  }

  [Fact]
  public async Task Navigate_PublicDataUnavailable_OrdinaryLinksStillOpenTheUnit()
  {
    await using var context = await chromium.OpenContextAsync(factory);
    var page = await context.NewPageAsync();
    await page.RouteAsync("**/courses/public.json", route => route.FulfillAsync(new() { Status = 503 }));
    Assert.Equal(200, (await page.GotoAsync("/courses")).Status);
    await page.Locator($"#course-list a[href='{CoursePath}']").ClickAsync();
    await page.Locator($"#course-detail a[href='{UnitPath}']").ClickAsync();

    await Expect(page).ToHaveURLAsync(UnitPath);
    await Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Equations", Exact = true })).ToBeVisibleAsync();
  }
}
