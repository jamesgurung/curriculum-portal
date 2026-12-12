using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Integration.SchemeBuilder;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "SchemeBuilder")]
public class BuilderPageTests
{
  private static readonly string[] FeedbackActions = ["Fix definition", "Add context"];

  [Theory]
  [InlineData("lead@example.test", true)]
  [InlineData("teacher@example.test", false)]
  public async Task Get_ExistingAssessment_ExposesCompletionAndFeedbackAccordingToEditAccess(string email, bool canEdit)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.AddCourseAsync();
    await scenario.Courses.UpdateUnitAsync(new()
    {
      PartitionKey = "science", RowKey = "energy", Title = "Energy", YearGroup = 8,
      KeyKnowledgeStatus = 2, AssessmentStatus = 1, RevisionQuizStatus = 2
    }, cancellationToken);
    await scenario.Courses.UploadCourseEvaluationAsync("science", new()
    {
      Units = [new("energy", "Energy", new() { RecommendedActions =
        [new() { Priority = 3, Action = "Add context" }, new() { Priority = 1, Action = "Fix definition" }, new() { Priority = 1, Action = " " }] }, new())]
    }, cancellationToken);
    var options = TestOptions.Create();
    using var evaluations = new CourseEvaluationService(scenario.Courses, null, null, options, NullLogger<CourseEvaluationService>.Instance);
    var page = new BuildModel(scenario.Courses, evaluations, scenario.Config, new PageAntiforgery(), options)
    {
      PageContext = CurriculumScenario.PageContext(email)
    };

    Assert.IsType<PageResult>(await page.OnGetAsync("science", "energy"));

    Assert.Equal("Year 8 Science", page.CourseTitle);
    Assert.Equal("Energy", page.UnitTitle);
    Assert.Equal(canEdit, page.IsEditor);
    Assert.Equal(("true", "false", "true"), (page.KeyKnowledgeCompleteJson, page.AssessmentCompleteJson, page.QuizCompleteJson));
    Assert.Equal(canEdit, page.IsKeyKnowledgeFeedbackStale);
    Assert.Equal(canEdit ? FeedbackActions : [], page.KeyKnowledgeFeedback.Select(item => item.Action));
  }
}
