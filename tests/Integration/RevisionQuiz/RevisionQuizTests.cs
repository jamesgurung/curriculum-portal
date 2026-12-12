using CurriculumPortal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace CurriculumPortal.Tests.Integration.RevisionQuiz;

[Trait("Category", "Integration")]
[Trait("Feature", "RevisionQuiz")]
[Trait("Infrastructure", "Browser")]
public sealed class RevisionQuizTests(BrowserFixture chromium, BrowserAppFactory factory) : IClassFixture<BrowserAppFactory>, IDisposable
{
  public void Dispose() => factory.EndCase();

  [Fact]
  public async Task Answer_MissedQuestionThenCorrectRetry_CompletesAndCanRestart()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var courses = factory.Services.GetRequiredService<CourseService>();
    var unit = await courses.TryGetUnitAsync("algebra", AppFactory.UnitId, cancellationToken);
    unit.KeyKnowledgeStatus = 2;
    await courses.UpdateUnitAsync(unit, cancellationToken);
    await courses.UploadBlobAsync(unit.RowKey, new KeyKnowledge
    {
      RevisionQuiz = [new() { Question = "What is 2 + 2?", CorrectAnswer = "4", IncorrectAnswer = "5" }]
    }, cancellationToken);

    await using var context = await chromium.OpenContextAsync(factory);
    var page = await context.NewPageAsync();
    await page.Clock.InstallAsync(new() { TimeString = "2026-01-12T09:00:00Z" });
    var path = $"/courses/algebra/{unit.RowKey}";
    Assert.Equal(200, (await page.GotoAsync(path)).Status);
    await page.GetByRole(AriaRole.Button, new() { Name = "Help me revise" }).ClickAsync();
    await Expect(page).ToHaveURLAsync(path + "/quiz");
    await page.Clock.PauseAtAsync("2026-01-12T10:00:00Z");

    var incorrect = page.GetByRole(AriaRole.Button, new() { Name = "5", Exact = true });
    var correct = page.GetByRole(AriaRole.Button, new() { Name = "4", Exact = true });
    await incorrect.ClickAsync();
    await Expect(correct).ToBeDisabledAsync();
    await page.Clock.FastForwardAsync(2000);
    await Expect(page.Locator("#question")).ToHaveTextAsync("What is 2 + 2?");
    await correct.ClickAsync();
    await page.Clock.FastForwardAsync(1000);
    await Expect(page.Locator(".congratulations")).ToBeVisibleAsync();

    await page.GetByRole(AriaRole.Button, new() { Name = "Restart" }).ClickAsync();
    await Expect(correct).ToBeEnabledAsync();
    await Expect(page.Locator(".congratulations")).ToBeHiddenAsync();
  }
}
