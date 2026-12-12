using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Integration.CourseEvaluations;

[Trait("Category", "Integration")]
[Trait("Feature", "CourseEvaluations")]
[Trait("Infrastructure", "InProcess")]
public class EvaluationReportTests
{
  [Theory]
  [InlineData("test-model", 0, true, false, false)]
  [InlineData("test-model", 1, true, true, true)]
  [InlineData("previous-model", 0, true, true, true)]
  [InlineData("test-model", 0, false, true, false)]
  public async Task GetReport_StoredEvaluationComparedWithSources_FlagsOutdatedSections(string model, int sourceDaysLater,
    bool sameRoster, bool staleOverview, bool staleUnit)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var curriculum = await CurriculumScenario.CreateAsync();
    await curriculum.AddCourseAsync();
    var evaluatedAt = new DateTimeOffset(2024, 3, 1, 10, 0, 0, TimeSpan.Zero);
    await curriculum.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "unit",
      EvaluationUpdatedAt = evaluatedAt.AddDays(sourceDaysLater) }, cancellationToken);
    await curriculum.Courses.UploadCourseEvaluationAsync("science", new CourseEvaluation
    {
      Overall = new() { Model = model, EvaluationSourceUpdatedAt = evaluatedAt, SourceUnitIds = [sameRoster ? "unit" : "old"] },
      Units = [new("unit", "Circuits", new(), new()) { Model = model, EvaluationSourceUpdatedAt = evaluatedAt }]
    }, cancellationToken);
    using var scenario = new AIScenario(courses: curriculum.Courses);
    using var evaluations = new CourseEvaluationService(curriculum.Courses, scenario.AI, scenario.Budget, scenario.Options,
      NullLogger<CourseEvaluationService>.Instance);
    var page = new CourseEvaluationModel(curriculum.Courses, evaluations, curriculum.Config, new PageAntiforgery())
      { PageContext = CurriculumScenario.PageContext() };

    Assert.IsType<PageResult>(await page.OnGetAsync("science"));
    Assert.Equal(staleOverview, page.Report.IsOverviewStale);
    Assert.Equal(staleUnit, page.Report.IsUnitStale("unit"));
    Assert.False(page.Report.CanEvaluateCourse);
  }

  [Theory]
  [InlineData("", typeof(BadRequestObjectResult))]
  [InlineData("missing", typeof(NotFoundObjectResult))]
  [InlineData("science", typeof(ForbidResult))]
  public async Task GetReport_UnknownCourseOrUnassignedTeacher_ReturnsAppropriateResult(string id, Type expectedType)
  {
    var curriculum = await CurriculumScenario.CreateAsync();
    await curriculum.AddCourseAsync();
    var page = new CourseEvaluationModel(curriculum.Courses, null, curriculum.Config, new PageAntiforgery())
      { PageContext = CurriculumScenario.PageContext(email: "other@example.test") };
    Assert.IsType(expectedType, await page.OnGetAsync(id));
    Assert.Null(page.Report);
  }

  [Fact]
  public async Task ListReports_MixedCourses_GroupsUnitsAndIncludesOnlyEvaluatedCourses()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var curriculum = await CurriculumScenario.CreateAsync();
    await curriculum.AddCourseAsync();
    await curriculum.AddCourseAsync("arts", "Art");
    await curriculum.Courses.UpdateUnitAsync(new() { PartitionKey = "arts", RowKey = "pastels" }, cancellationToken);
    await curriculum.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "cells" }, cancellationToken);
    await curriculum.Courses.UploadCourseEvaluationAsync("science", new CourseEvaluation(), cancellationToken);
    var page = new CourseEvaluationsModel(curriculum.Courses) { PageContext = CurriculumScenario.PageContext(role: Roles.Admin) };
    await page.OnGetAsync();
    var report = Assert.Single(page.Reports);
    Assert.Equal("science", report.CourseId);
    Assert.Equal("cells", Assert.Single(report.Units).RowKey);
    Assert.Equal(2, report.MaximumPriority);
  }
}
