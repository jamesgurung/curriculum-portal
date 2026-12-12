using System.Net;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Curriculum;

[Trait("Category", "Integration")]
[Trait("Feature", "Curriculum")]
public class MaterialEditingTests(AppFactory portal) : IClassFixture<AppFactory>
{
  public static TheoryData<string, string, string, string, HttpStatusCode> RestrictedOperations
  {
    get
    {
      var cases = new TheoryData<string, string, string, string, HttpStatusCode>();
      (string Method, string Suffix)[] operations = [
        ("DELETE", ""), ("POST", "/key-knowledge"), ("POST", "/quiz"),
        ("POST", "/assessment"), ("POST", "/assessment-complete"), ("PUT", "/rename")
      ];
      foreach (var (method, suffix) in operations)
      {
        cases.Add(method, "restricted/restricted-unit", suffix, null, HttpStatusCode.BadRequest);
        cases.Add(method, "restricted/restricted-unit", suffix, Roles.Teacher, HttpStatusCode.Forbidden);
        cases.Add(method, "missing/unit", suffix, Roles.Admin, HttpStatusCode.NotFound);
        cases.Add(method, "restricted/missing", suffix, Roles.Admin, HttpStatusCode.NotFound);
      }
      return cases;
    }
  }

  [Theory]
  [MemberData(nameof(RestrictedOperations))]
  public async Task EditMaterial_MissingResourcesOrPermissions_RejectsBeforeChangingPublishedContent(
    string method, string resource, string suffix, string verifiedRole, HttpStatusCode expected)
  {
    var scenario = await CourseEditorScenario.CreateAsync(portal, "restricted", "admin@example.test");
    using var client = verifiedRole is null ? portal.NewClient(Roles.Admin) : await portal.NewEditorAsync(verifiedRole);
    using var request = new HttpRequestMessage(new HttpMethod(method), $"/courses/{resource}/build{suffix}")
    {
      Content = JsonContent.Create(new { value = "Changed" })
    };

    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    var unit = await scenario.ReadUnitAsync();
    Assert.Equal(("First unit", 0, 0, 0), (unit.Title, unit.KeyKnowledgeStatus, unit.RevisionQuizStatus, unit.AssessmentStatus));
  }

  [Fact]
  public async Task OpenPublishedUnit_EmbeddedImageAndMarkup_RendersImageAndEncodesSurroundingText()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, "public-knowledge");
    var unit = await scenario.ReadUnitAsync();
    unit.KeyKnowledgeStatus = 2;
    unit.WhyThis = "Learn about angles";
    unit.WhyNow = "After fractions";
    await scenario.Courses.UpdateUnitAsync(unit, token);
    await scenario.Courses.UploadBlobAsync(unit.RowKey, new KeyKnowledge
    {
      DeclarativeKnowledge = ["<angle> [img:1] & [img:2]"],
      ProceduralKnowledge = ["Measure <90 degrees"],
      Images = [new() { Index = 1, Content = "https://example.test/angle.png", Width = 12 }]
    }, token);
    using var visitor = portal.NewClient();

    var html = await visitor.GetStringAsync($"/courses/{scenario.CourseId}/{unit.RowKey}", token);

    Assert.Contains("Learn about angles", html);
    Assert.Contains("After fractions", html);
    Assert.Contains("&lt;angle&gt;", html);
    Assert.Contains("src=\"https://example.test/angle.png\"", html);
    Assert.Contains("width:24mm", html);
    Assert.DoesNotContain("[img:", html);
    Assert.Contains("Measure &lt;90 degrees", html);
  }

  [Theory]
  [InlineData(0, 1, "Both key knowledge sections are required.")]
  [InlineData(5, 0, "Both key knowledge sections are required.")]
  [InlineData(4, 1, "There must be at least 5 declarative knowledge items.")]
  [InlineData(5, 1, null)]
  public async Task CompleteKeyKnowledge_SectionCounts_RequiresBothSectionsAndFiveDeclarativeItems(int declarative, int procedural, string error)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"knowledge-{declarative}-{procedural}");
    using var editor = await portal.NewEditorAsync();
    using var save = await editor.PostAsJsonAsync(scenario.UnitPath + "/key-knowledge", new KeyKnowledge
    {
      DeclarativeKnowledge = [.. Enumerable.Range(1, declarative).Select(n => $"Fact {n}")],
      ProceduralKnowledge = [.. Enumerable.Range(1, procedural).Select(n => $"Step {n}")]
    }, cancellationToken);
    Assert.Equal(HttpStatusCode.NoContent, save.StatusCode);
    Assert.Equal(1, (await scenario.ReadUnitAsync()).KeyKnowledgeStatus);

    using var complete = await editor.PostAsync(scenario.UnitPath + "/key-knowledge-complete", null, cancellationToken);

    Assert.Equal(error == null ? HttpStatusCode.NoContent : HttpStatusCode.BadRequest, complete.StatusCode);
    if (error != null) Assert.Equal(error, await complete.Content.ReadFromJsonAsync<string>(cancellationToken));
    Assert.Equal(error == null ? 2 : 1, (await scenario.ReadUnitAsync()).KeyKnowledgeStatus);
    using var delete = await editor.DeleteAsync(scenario.UnitPath, cancellationToken);
    Assert.Equal(HttpStatusCode.BadRequest, delete.StatusCode);
    Assert.NotNull(await scenario.ReadUnitAsync());
  }

  [Fact]
  public async Task CompleteQuiz_ValidDraft_PublishesRevisionQuestionsUntilKnowledgeIsCleared()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, "publish-quiz");
    using var editor = await portal.NewEditorAsync();
    await scenario.Courses.UploadBlobAsync(scenario.UnitId, new KeyKnowledge { DeclarativeKnowledge = ["Squares have four sides."] }, cancellationToken);
    var bank = new QuestionBank
    {
      Questions = [new() { Question = "Sides of a square?", CorrectAnswer = "4", IncorrectAnswer1 = "1", IncorrectAnswer2 = "2", IncorrectAnswer3 = "3" }]
    };
    using var save = await editor.PostAsJsonAsync(scenario.UnitPath + "/quiz", bank, cancellationToken);
    Assert.Equal(HttpStatusCode.NoContent, save.StatusCode);
    Assert.Equal(1, (await scenario.ReadUnitAsync()).RevisionQuizStatus);

    using var complete = await editor.PostAsync(scenario.UnitPath + "/quiz-complete", null, cancellationToken);

    Assert.Equal(HttpStatusCode.NoContent, complete.StatusCode);
    Assert.Equal(2, (await scenario.ReadUnitAsync()).RevisionQuizStatus);
    var knowledge = await scenario.Courses.GetBlobAsync<KeyKnowledge>(scenario.UnitId, cancellationToken);
    var question = Assert.Single(knowledge.RevisionQuiz);
    Assert.Equal(("Sides of a square?", "4", "1"), (question.Question, question.CorrectAnswer, question.IncorrectAnswer));
    Assert.Equal("Squares have four sides.", Assert.Single(knowledge.DeclarativeKnowledge));

    using var clear = await editor.PostAsJsonAsync(scenario.UnitPath + "/key-knowledge", new KeyKnowledge(), cancellationToken);
    Assert.Equal(HttpStatusCode.NoContent, clear.StatusCode);
    var cleared = await scenario.ReadUnitAsync();
    Assert.Equal((0, 0), (cleared.KeyKnowledgeStatus, cleared.RevisionQuizStatus));
    Assert.Empty((await scenario.Courses.GetBlobAsync<QuestionBank>(scenario.UnitId, cancellationToken)).Questions);
    Assert.Empty((await scenario.Courses.GetBlobAsync<KeyKnowledge>(scenario.UnitId, cancellationToken)).RevisionQuiz);
  }

  [Theory]
  [InlineData("empty", "At least one quiz question is required.")]
  [InlineData("question", "Quiz questions cannot be blank.")]
  [InlineData("correct", "Every quiz question must have a correct answer.")]
  [InlineData("incorrect", "Every quiz question must have three incorrect answers.")]
  public async Task CompleteQuiz_IncompleteQuestion_RejectsPublication(string missing, string error)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, "invalid-quiz-" + missing);
    using var editor = await portal.NewEditorAsync();
    var bank = new QuestionBank();
    if (missing != "empty")
    {
      bank.Questions.Add(new()
      {
        Question = missing == "question" ? " " : "Sides?", CorrectAnswer = missing == "correct" ? "" : "4",
        IncorrectAnswer1 = "1", IncorrectAnswer2 = "2", IncorrectAnswer3 = missing == "incorrect" ? "" : "3"
      });
    }

    await scenario.Courses.UploadBlobAsync(scenario.UnitId, bank, cancellationToken);

    using var response = await editor.PostAsync(scenario.UnitPath + "/quiz-complete", null, cancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(error, await response.Content.ReadFromJsonAsync<string>(cancellationToken));
    Assert.Empty((await scenario.Courses.GetBlobAsync<KeyKnowledge>(scenario.UnitId, cancellationToken)).RevisionQuiz);
  }

  [Theory]
  [InlineData(0, "Assessment must contain at least one question.")]
  [InlineData(3, "All multiple-choice questions must have four choices.")]
  [InlineData(4, null)]
  public async Task CompleteAssessment_MultipleChoiceDraft_ValidatesBeforePublishing(int choices, string error)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"assessment-choices-{choices}");
    using var editor = await portal.NewEditorAsync();
    var assessment = new Assessment();
    if (choices > 0)
    {
      assessment.Sections.Add(new() { Questions = [new()
      {
        Question = "Sides of a triangle?", MarkScheme = "3", Answers = [.. Enumerable.Range(1, choices).Select(n => n.ToString())]
      }] });
    }

    using var save = await editor.PostAsJsonAsync(scenario.UnitPath + "/assessment", assessment, cancellationToken);
    Assert.Equal(HttpStatusCode.NoContent, save.StatusCode);
    var draftStatus = choices == 0 ? 0 : 1;
    Assert.Equal(draftStatus, (await scenario.ReadUnitAsync()).AssessmentStatus);

    using var complete = await editor.PostAsync(scenario.UnitPath + "/assessment-complete", null, cancellationToken);

    Assert.Equal(error == null ? HttpStatusCode.NoContent : HttpStatusCode.BadRequest, complete.StatusCode);
    if (error != null) Assert.Equal(error, await complete.Content.ReadFromJsonAsync<string>(cancellationToken));
    Assert.Equal(error == null ? 2 : draftStatus, (await scenario.ReadUnitAsync()).AssessmentStatus);
  }
}
