using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.CourseEvaluations;

[Trait("Category", "Integration")]
[Trait("Feature", "CourseEvaluations")]
[Trait("Infrastructure", "InProcess")]
public class EvaluationRefreshTests
{
  [Fact]
  public async Task Refresh_CurrentOrIneligibleCourses_LeavesReportsUntouchedWithoutCheckingUsage()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var curriculum = await CurriculumScenario.CreateAsync();
    using var scenario = new EvaluationRefreshScenario(curriculum, 12000);
    await scenario.SeedAsync("current", 2, unitStale: false);
    await scenario.SeedAsync("ks4", 3, stage: 4);
    await curriculum.AddCourseAsync("unevaluated");

    await scenario.RunAsync(TestContext.Current.CancellationToken);

    var current = await curriculum.Courses.TryGetCourseEvaluationAsync("current", cancellationToken);
    Assert.Equal(EvaluationRefreshScenario.SourceDate.AddDays(-2), Assert.Single(current.Units).GeneratedAt);
    Assert.Equal("old-model", Assert.Single((await curriculum.Courses.TryGetCourseEvaluationAsync("ks4", cancellationToken)).Units).Model);
    Assert.Null(await curriculum.Courses.TryGetCourseEvaluationAsync("unevaluated", cancellationToken));
    Assert.Equal(0, scenario.UsageChecks);
  }

  [Theory]
  [InlineData(12000)]
  [InlineData(19999)]
  public async Task Refresh_EnoughBudgetForUnitButNotItsStaleOverview_DefersBothSections(int budget)
  {
    var curriculum = await CurriculumScenario.CreateAsync();
    using var scenario = new EvaluationRefreshScenario(curriculum, budget);
    await scenario.SeedAsync("physics", 3, overviewStale: true);

    await scenario.RunAsync(TestContext.Current.CancellationToken);

    var report = await curriculum.Courses.TryGetCourseEvaluationAsync("physics", TestContext.Current.CancellationToken);
    Assert.Equal("old-model", report.Overall.Model);
    Assert.Equal("old-model", Assert.Single(report.Units).Model);
    Assert.Equal(1, scenario.UsageChecks);
  }

  [Fact]
  public async Task Refresh_BudgetForOneUnit_UpdatesOldestEligibleSectionAndDefersNewerWork()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var curriculum = await CurriculumScenario.CreateAsync();
    using var scenario = new EvaluationRefreshScenario(curriculum, 12000);
    await scenario.SeedAsync("a-newer", 1);
    await scenario.SeedAsync("z-older", 2);

    await scenario.RunAsync(TestContext.Current.CancellationToken);

    var older = await curriculum.Courses.TryGetCourseEvaluationAsync("z-older", cancellationToken);
    var updated = Assert.Single(older.Units);
    Assert.Equal("test-model", updated.Model);
    Assert.Equal("Add key knowledge for this unit.", Assert.Single(updated.KeyKnowledge.RecommendedActions).Action);
    Assert.Equal(EvaluationRefreshScenario.SourceDate, older.Overall.GeneratedAt);
    var deferred = Assert.Single((await curriculum.Courses.TryGetCourseEvaluationAsync("a-newer", cancellationToken)).Units);
    Assert.Equal(("old-model", EvaluationRefreshScenario.SourceDate.AddDays(-1)), (deferred.Model, deferred.GeneratedAt));
  }
}
