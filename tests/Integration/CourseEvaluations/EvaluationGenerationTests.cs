using System.Collections.Concurrent;
using System.Net;
using CurriculumPortal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;

namespace CurriculumPortal.Tests.Integration.CourseEvaluations;

[Trait("Category", "Integration")]
[Trait("Feature", "CourseEvaluations")]
public class EvaluationGenerationTests(AppFactory portal) : IClassFixture<AppFactory>
{
  [Fact]
  public async Task EvaluateCourse_MixedMaterials_SendsRelevantEvidenceAndPublishesPrioritisedReport()
  {
    var token = TestContext.Current.CancellationToken;
    var courses = portal.Services.GetRequiredService<CourseService>();
    await courses.UpdateCourseAsync(new() { PartitionKey = "course", RowKey = "music", KeyStage = 3, Name = "Music",
      Leaders = "teacher@example.test" }, token);
    await courses.UpdateUnitAsync(new() { PartitionKey = "music", RowKey = "pitch", Title = "Pitch", YearGroup = 7 }, token);
    await courses.UpdateUnitAsync(new() { PartitionKey = "music", RowKey = "rhythm", Title = "Rhythm", YearGroup = 8,
      Term = "Spring", WhyThis = "Read music", WhyNow = "Build on pitch", KeyKnowledgeStatus = 2, AssessmentStatus = 2 }, token);
    await courses.UpdateUnitAsync(new() { PartitionKey = "music", RowKey = "song", Title = "Song", YearGroup = 9 }, token);
    await courses.UploadBlobAsync("rhythm", new KeyKnowledge
    {
      DeclarativeKnowledge = ["A minim lasts two beats."], ProceduralKnowledge = ["Clap a rhythm."]
    }, token);
    const string image = "https://example.test/score.png";
    await courses.UploadBlobAsync("rhythm", new Assessment
    {
      Sections = [
        new() { Title = "Recap", Questions = [
          new() { Question = "Read\r\nthe pitch.", Marks = 1, Image = image, Answers = ["A", "B"], MarkScheme = "A" }] },
        new() { Title = "Application", Questions = [
          new() { Question = "Count beats.", Marks = 2, SuccessCriteria = ["Keep time."], MarkScheme = "Steady tempo\nCorrect count" },
          new() { Question = "Private draft", Marks = 0 }] }
      ]
    }, token);
    using var admin = await portal.NewEditorAsync(Roles.Admin);
    var requests = new ConcurrentDictionary<string, string>();
    using var script = portal.Ai.Expect(4, request =>
    {
      var name = request.GetProperty("text").GetProperty("format").GetProperty("name").GetString();
      if (!requests.TryAdd(name, request.GetProperty("input")[1].GetProperty("content").ToString())) return null;
      return name switch
      {
        "courseOverallEvaluation" => """
          {"sequencingOverview":"Pitch precedes rhythm","coverageBalanceOverview":"Covers both skills",
           "sequencingRecommendedActions":[{"priority":1,"action":"Revisit pitch"}],
           "coverageBalanceRecommendedActions":[{"priority":2,"action":"Add composition"}]}
          """,
        "assessmentRecapEvaluation" => """{"overview":"Recalls pitch","recommendedActions":[{"priority":3,"action":"Add a recap"}]}""",
        "keyKnowledgeEvaluation" => """
          {"overview":"Clear knowledge","recommendedActions":[{"priority":4,"action":"Add examples"},{"priority":1,"action":"Define beat"}]}
          """,
        "assessmentEvaluation" => """
          {"overview":"Good challenge","alignmentRecommendedActions":[{"priority":2,"action":"Check pitch"}],
           "designRecommendedActions":[{"priority":3,"action":"Extend timing"}]}
          """,
        _ => null
      };
    });

    using var response = await admin.PostAsync("/courses/music/evaluate", null, token);
    Assert.Contains("event: result", await response.Content.ReadAsStringAsync(token));

    Assert.Contains("Clap a rhythm.", requests["courseOverallEvaluation"]);
    Assert.Contains("Build on pitch", requests["keyKnowledgeEvaluation"]);
    Assert.Contains("Rhythm (current unit)", requests["keyKnowledgeEvaluation"]);
    var assessment = requests["assessmentEvaluation"];
    Assert.Contains(image, assessment);
    Assert.Contains("[Image 1] Read the pitch. (1 mark)", assessment);
    Assert.Contains("Steady tempo", assessment);
    Assert.Contains("Keep time.", assessment);
    Assert.DoesNotContain("Private draft", assessment);
    var recap = requests["assessmentRecapEvaluation"];
    Assert.Contains("[Image] Read the pitch.", recap);
    Assert.DoesNotContain(image, recap);
    Assert.DoesNotContain("Mark scheme", recap);
    Assert.DoesNotContain("Count beats.", recap);
    Assert.Contains("no completed assessment", recap);

    var saved = await courses.TryGetCourseEvaluationAsync("music", token);
    Assert.Equal(["pitch", "rhythm", "song"], saved.Overall.SourceUnitIds);
    Assert.Equal([1, 4], saved.Units[1].KeyKnowledge.RecommendedActions.Select(a => a.Priority));
    using var teacher = portal.NewClient(Roles.Teacher);
    var report = await teacher.GetStringAsync("/courses/music/evaluation", token);
    Assert.Contains("Revisit pitch", report);
    Assert.Contains("Add composition", report);
    Assert.Contains("Add a recap", report);
    Assert.Contains("Define beat", report);
    Assert.Contains("Check pitch", report);
    Assert.Contains("Extend timing", report);
  }

  [Fact]
  public async Task RegenerateOverview_ProviderFailureThenRetry_PreservesUnitFeedbackAndReplacesOverviewOnlyOnSuccess()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, "overview");
    await scenario.Courses.UploadCourseEvaluationAsync(scenario.CourseId, new()
    {
      Overall = new() { SequencingOverview = "Original" },
      Units = [new(scenario.UnitId, "First unit", new() { Overview = "Keep this" }, new())]
    }, token);
    using var teacher = await portal.NewEditorAsync();
    var valid = false;
    using var script = portal.Ai.Expect(4, request => request.GetProperty("text").GetProperty("format").GetProperty("name").GetString() switch
    {
      "courseOverallEvaluation" => """{"sequencingOverview":"Revised"}""",
      "assessmentRecapEvaluation" => valid ? """{"overview":"Recap"}""" : "broken",
      _ => null
    });

    using var failed = await teacher.PostAsync("/courses/overview/evaluate/overview", null, token);
    Assert.Contains("event: error", await failed.Content.ReadAsStringAsync(token));
    var original = await scenario.Courses.TryGetCourseEvaluationAsync(scenario.CourseId, token);
    Assert.Equal("Original", original.Overall.SequencingOverview);
    valid = true;
    using var retry = await teacher.PostAsync("/courses/overview/evaluate/overview", null, token);
    Assert.Contains("event: result", await retry.Content.ReadAsStringAsync(token));


    var saved = await scenario.Courses.TryGetCourseEvaluationAsync(scenario.CourseId, token);
    Assert.Equal("Revised", saved.Overall.SequencingOverview);
    Assert.Equal("Recap", saved.Overall.AssessmentRecapOverview);
    Assert.Equal("Keep this", Assert.Single(saved.Units).KeyKnowledge.Overview);
  }

  public static TheoryData<string, string, string, HttpStatusCode> UnavailableEvaluations
  {
    get
    {
      var cases = new TheoryData<string, string, string, HttpStatusCode>();
      foreach (var suffix in new[] { "", "/overview", "/units/missing" })
      {
        if (suffix != "/overview") cases.Add("algebra", suffix, null, HttpStatusCode.BadRequest);
        cases.Add("absent", suffix, Roles.Admin, HttpStatusCode.NotFound);
        cases.Add("senior", suffix, Roles.Admin, HttpStatusCode.BadRequest);
        cases.Add("private", suffix, Roles.Teacher, HttpStatusCode.Forbidden);
        if (suffix.Length > 0) cases.Add("algebra", suffix, Roles.Teacher, HttpStatusCode.NotFound);
      }
      return cases;
    }
  }

  [Theory]
  [MemberData(nameof(UnavailableEvaluations))]
  public async Task EvaluateCourse_UnavailableOrRestrictedFeedback_RejectsRequestsBeforeGeneration(
    string courseId, string suffix, string verifiedRole, HttpStatusCode expected)
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, "senior");
    var course = await scenario.Courses.TryGetCourseAsync("senior", token);
    course.KeyStage = 4;
    await scenario.Courses.UpdateCourseAsync(course, token);
    await CourseEditorScenario.CreateAsync(portal, "private", "admin@example.test");
    using var client = verifiedRole is null ? portal.NewClient(Roles.Admin) : await portal.NewEditorAsync(verifiedRole);

    using var response = await client.PostAsync($"/courses/{courseId}/evaluate{suffix}", null, token);

    Assert.Equal(expected, response.StatusCode);
    Assert.Null(await scenario.Courses.TryGetCourseEvaluationAsync("senior", token));
  }

  [Theory]
  [InlineData(0, "Add key knowledge for this unit.", "Add an assessment for this unit.")]
  [InlineData(1, "Complete the key knowledge for this unit.", "Complete the assessment for this unit.")]
  public async Task RegenerateUnit_MissingOrIncompleteMaterial_StreamsProgressAndPersistsPriorityOneActions(int status,
    string knowledgeAction, string assessmentAction)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = await portal.NewEditorAsync();
    var courses = portal.Services.GetRequiredService<CourseService>();
    var courseId = $"evaluation-{status}";
    var unitId = $"circuits-{status}";
    var sourceDate = new DateTimeOffset(2024, 3, 1, 10, 0, 0, TimeSpan.Zero);
    await courses.UpdateCourseAsync(new() { PartitionKey = "course", RowKey = courseId, KeyStage = 3, Name = "Physics",
      Leaders = "teacher@example.test" }, cancellationToken);
    await courses.UpdateUnitAsync(new() { PartitionKey = courseId, RowKey = unitId, Title = "Circuits",
      EvaluationUpdatedAt = sourceDate, KeyKnowledgeStatus = status, AssessmentStatus = status }, cancellationToken);
    await courses.UploadCourseEvaluationAsync(courseId, new() { Overall = new() { SequencingOverview = "Keep this feedback." },
      Units = [new(unitId, "Circuits", new(), new())] }, cancellationToken);

    using var response = await client.PostAsync($"/courses/{courseId}/evaluate/units/{unitId}", null, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("text/event-stream", response.Content.Headers.ContentType.MediaType);
    var stream = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
    Assert.Contains("event: progress", stream);
    Assert.Contains("\"percentage\":100", stream);
    Assert.Contains("event: result", stream);
    var evaluation = await courses.TryGetCourseEvaluationAsync(courseId, cancellationToken);
    Assert.Equal("Keep this feedback.", evaluation.Overall.SequencingOverview);
    var unit = Assert.Single(evaluation.Units);
    Assert.Equal((unitId, sourceDate), (unit.UnitId, unit.EvaluationSourceUpdatedAt));
    var knowledge = Assert.Single(unit.KeyKnowledge.RecommendedActions);
    var assessment = Assert.Single(unit.Assessment.DesignRecommendedActions);
    Assert.Equal((knowledgeAction, 1), (knowledge.Action, knowledge.Priority));
    Assert.Equal((assessmentAction, 1), (assessment.Action, assessment.Priority));
  }
}
