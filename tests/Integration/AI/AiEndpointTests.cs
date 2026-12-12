using System.Net;
using System.Text.Json;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.AI;

[Trait("Category", "Integration"), Trait("Feature", "AI")]
public sealed class AiEndpointTests(AppFactory factory) : IClassFixture<AppFactory>
{
  private static readonly string[] TriangleKnowledge = ["A triangle has three sides."];

  [Theory]
  [InlineData("/courses/build/ai/import", "Text assessment data is required.")]
  [InlineData("/courses/build/ai/generatekeyknowledge", "Learning outcomes are required.")]
  [InlineData("/courses/algebra/build/ai/generatemarkscheme", "Question is required.")]
  [InlineData("/courses/algebra/unit/build/ai/enhancekeyknowledge", "Add key knowledge statements before enhancing them.")]
  [InlineData("/courses/build/ai/generatequestions", "Invalid request data.")]
  public async Task GenerateContent_MissingInput_ReturnsValidationError(string path, string expected)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = await factory.NewEditorAsync();
    using var response = await client.PostAsJsonAsync(path, new { }, cancellationToken);
    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(expected, await response.Content.ReadFromJsonAsync<string>(cancellationToken));
  }

  [Theory]
  [InlineData(-1, 0)]
  [InlineData(21, 0)]
  [InlineData(0, -1)]
  [InlineData(0, 21)]
  public async Task GenerateQuestions_CountOutsideRange_ReturnsBadRequest(int multipleChoiceCount, int shortAnswerCount)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = await factory.NewEditorAsync();
    using var response = await client.PostAsJsonAsync("/courses/build/ai/generatequestions", new
    {
      multipleChoiceCount, shortAnswerCount, declarativeKnowledge = TriangleKnowledge
    }, cancellationToken);
    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal("Invalid request data.", await response.Content.ReadFromJsonAsync<string>(cancellationToken));
  }

  [Theory]
  [InlineData("missing", "every unit exactly once")]
  [InlineData("duplicate", "duplicate or incomplete")]
  [InlineData("foreign", "incorrect unit IDs")]
  [InlineData("valid", null)]
  public async Task EnhanceRationales_ProviderReturnsUnitIds_OnlyCommitsCompleteMatchingSet(string state, string error)
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(factory, $"rationale-{state}");
    await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = scenario.CourseId, RowKey = "second", YearGroup = 8,
      Title = "Second unit", WhyNow = "Existing" }, token);
    using var admin = await factory.NewEditorAsync(Roles.Admin);
    var ids = new List<string> { scenario.UnitId };
    if (state != "missing") ids.Add(state switch { "duplicate" => scenario.UnitId, "foreign" => "unknown", _ => "second" });
    var output = JsonSerializer.Serialize(new { rationales = ids.Select(id => new { unitId = id, whyThis = id, whyNow = "Updated" }) });

    var stream = await GenerateAsync(admin, scenario.CoursePath + "/ai/enhancerationales", null, "courseRationales", output);

    var first = await scenario.ReadUnitAsync();
    var second = await scenario.Courses.TryGetUnitAsync(scenario.CourseId, "second", token);
    if (error != null)
    {
      Assert.Contains("event: error", stream);
      Assert.Contains(error, stream);
      Assert.DoesNotContain("event: result", stream);
      Assert.Null(first.WhyThis);
      Assert.Equal("Existing", second.WhyNow);
      return;
    }
    Assert.Contains("event: result", stream);
    Assert.Equal((scenario.UnitId, "Updated"), (first.WhyThis, first.WhyNow));
    Assert.Equal(("second", "Updated"), (second.WhyThis, second.WhyNow));
    Assert.NotNull(first.EvaluationUpdatedAt);
    Assert.NotNull(second.EvaluationUpdatedAt);
  }

  [Fact]
  public async Task GenerateQuiz_SeniorKnowledge_ReviewsBalancedBatchesAndReturnsDraftInSourceOrder()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(factory, "senior");
    var unit = await scenario.ReadUnitAsync();
    unit.YearGroup = 10;
    unit.KeyKnowledgeStatus = 2;
    await scenario.Courses.UpdateUnitAsync(unit, token);
    var items = Enumerable.Range(1, 41).Select(n => $"Fact {n:D2}.").ToList();
    await scenario.Courses.UploadBlobAsync(scenario.UnitId, new KeyKnowledge { DeclarativeKnowledge = items }, token);
    using var teacher = await factory.NewEditorAsync();
    var batches = new System.Collections.Concurrent.ConcurrentBag<string[]>();
    using var script = factory.Ai.Expect(4, request =>
    {
      var content = request.GetProperty("input")[1].GetProperty("content")[0].GetProperty("text").GetString();
      if (content.StartsWith('{'))
      {
        var bank = JsonSerializer.Deserialize<QuestionBank>(content, JsonDefaults.CamelCase);
        foreach (var question in bank.Questions) question.Question += " Reviewed";
        return JsonSerializer.Serialize(bank, JsonDefaults.CamelCase);
      }
      var facts = items.Where(item => content.Contains(item, StringComparison.Ordinal)).ToArray();
      batches.Add(facts);
      return JsonSerializer.Serialize(new { questions = new[] { new { question = facts.First(), correctAnswer = "Yes" } } });
    });

    using var response = await teacher.PostAsync(scenario.UnitPath + "/ai/generatequiz", null, token);
    var stream = await response.Content.ReadAsStringAsync(token);
    Assert.Contains("event: result", stream);
    Assert.Matches("Fact 01. Reviewed.*Fact 22. Reviewed", stream);
    Assert.Equal([20, 21], batches.Select(b => b.Length).Order());
    Assert.Equal(items, batches.SelectMany(b => b).Order());
    Assert.Empty((await scenario.Courses.GetBlobAsync<QuestionBank>(scenario.UnitId, token)).Questions);
    var summary = await teacher.GetStringAsync(scenario.CoursePath + "/summary", token);
    Assert.Contains("Fact 41.", summary);
  }

  public static TheoryData<string, string, string, string, string> Drafts => new()
  {
    { "/courses/build/ai/import", """{"value":"Name a shape."}""", "assessment",
      """{"sections":[{"title":"Geometry","questions":[]}]}""", "Geometry" },
    { "/courses/build/ai/generatekeyknowledge", """{"value":"Identify shapes"}""", "keyKnowledge",
      """{"declarativeKnowledge":["Triangles have three sides."]}""", "three sides" },
    { "/courses/algebra/" + AppFactory.UnitId + "/build/ai/enhancekeyknowledge",
      """{"proceduralKnowledge":["A triangle has three sides."]}""", "enhancedKeyKnowledge",
      """{"proceduralKnowledge":["Measure angles."]}""", "Measure angles" },
    { "/courses/build/ai/generatequestions", """{"shortAnswerCount":1,"declarativeKnowledge":["A triangle has three sides."]}""",
      "questions", """{"shortAnswerQuestions":[{"question":"How many sides?","answer":"Three"}]}""", "How many sides" }
  };

  [Theory]
  [MemberData(nameof(Drafts))]
  public async Task GenerateContent_ValidInputs_ReturnsDraftFromRequestedSchema(
    string path, string input, string schema, string output, string expected)
  {
    using var teacher = await factory.NewEditorAsync();

    var stream = await GenerateAsync(teacher, path, JsonSerializer.Deserialize<JsonElement>(input), schema, output);

    Assert.Contains("event: result", stream);
    Assert.Contains(expected, stream);
  }

  private async Task<string> GenerateAsync(HttpClient client, string path, object input, string schema, string output)
  {
    using var script = factory.Ai.Expect(1, request =>
    {
      Assert.Equal(schema, request.GetProperty("text").GetProperty("format").GetProperty("name").GetString());
      return output;
    });
    using var response = await client.PostAsJsonAsync(path, input, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("text/event-stream", response.Content.Headers.ContentType.MediaType);
    return await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
  }

  [Theory]
  [InlineData(1, "none")]
  [InlineData(4, "low")]
  [InlineData(6, "medium")]
  public async Task GenerateMarkScheme_QuestionType_SendsChoicesOrCriteriaWithImageAndAppropriateEffort(int marks, string effort)
  {
    var token = TestContext.Current.CancellationToken;
    using var teacher = await factory.NewEditorAsync();
    var question = new AssessmentQuestion
    {
      Question = "Find the angle.", Marks = marks, Image = "https://example.test/triangle.png",
      Answers = marks == 1 ? ["30", "45", "60", "90"] : null,
      SuccessCriteria = marks > 1 ? ["Justify each step"] : null
    };
    var scheme = marks == 1 ? "a" : "Show working";
    JsonElement sent = default;
    using var script = factory.Ai.Expect(1, request =>
    {
      sent = request.Clone();
      return JsonSerializer.Serialize(new { markScheme = scheme });
    });

    const string path = "/courses/mathematics/build/ai/generatemarkscheme";
    using var response = await teacher.PostAsJsonAsync(path, question, token);
    Assert.Equal(scheme, await response.Content.ReadFromJsonAsync<string>(token));
    Assert.Equal(effort, sent.GetProperty("reasoning").GetProperty("effort").GetString());
    var content = sent.GetProperty("input")[1].GetProperty("content");
    Assert.Contains(marks == 1 ? "d. 90" : "Justify each step", content[0].GetProperty("text").GetString());
    Assert.Equal(question.Image, content[1].GetProperty("image_url").GetString());
    question.MarkScheme = scheme;
    using var duplicate = await teacher.PostAsJsonAsync(path, question, token);
    Assert.Equal(HttpStatusCode.BadRequest, duplicate.StatusCode);
  }

  [Fact]
  public async Task EnhanceRationales_IncompleteMathsTiers_RejectsInvalidPrefixAndMissingTierBeforeGenerating()
  {
    var scenario = await CourseEditorScenario.CreateAsync(factory, "gcse-mathematics");
    using var admin = await factory.NewEditorAsync(Roles.Admin);
    var path = scenario.CoursePath + "/ai/enhancerationales";
    var token = TestContext.Current.CancellationToken;
    using var invalid = await admin.PostAsync(path, null, token);
    Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    Assert.Contains("Every unit title", await invalid.Content.ReadAsStringAsync(token));

    var unit = await scenario.ReadUnitAsync();
    unit.Title = "Higher - Calculus";
    await scenario.Courses.UpdateUnitAsync(unit, token);
    using var missing = await admin.PostAsync(path, null, token);

    Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
    Assert.Contains("at least one unit", await missing.Content.ReadAsStringAsync(token));
    Assert.Null((await scenario.ReadUnitAsync()).WhyThis);
  }

  [Theory]
  [InlineData("import", "")]
  [InlineData("generatekeyknowledge", "")]
  [InlineData("generatequestions", "")]
  [InlineData("generatemarkscheme", "/restricted-ai")]
  [InlineData("enhancerationales", "/restricted-ai")]
  [InlineData("generatequiz", "/restricted-ai/restricted-ai-unit")]
  [InlineData("enhancekeyknowledge", "/restricted-ai/restricted-ai-unit")]
  public async Task GenerateContent_MissingToken_BlocksRequestBeforeCallingProvider(string action, string resource)
  {
    var token = TestContext.Current.CancellationToken;
    await CourseEditorScenario.CreateAsync(factory, "restricted-ai", "admin@example.test");
    using var unverified = factory.NewClient(Roles.Admin);

    using var rejected = await unverified.PostAsJsonAsync($"/courses{resource}/build/ai/{action}", new { }, token);

    Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
    Assert.Equal("Invalid anti-forgery token.", await rejected.Content.ReadFromJsonAsync<string>(token));
  }

  [Theory]
  [InlineData("restricted-ai/restricted-ai-unit", "generatequiz", HttpStatusCode.Forbidden)]
  [InlineData("restricted-ai/restricted-ai-unit", "enhancekeyknowledge", HttpStatusCode.Forbidden)]
  [InlineData("algebra/absent", "generatequiz", HttpStatusCode.NotFound)]
  [InlineData("algebra/absent", "enhancekeyknowledge", HttpStatusCode.NotFound)]
  public async Task GenerateContent_RestrictedOrMissingUnit_BlocksRequestBeforeCallingProvider(
    string resource, string action, HttpStatusCode expected)
  {
    await CourseEditorScenario.CreateAsync(factory, "restricted-ai", "admin@example.test");
    using var teacher = await factory.NewEditorAsync();
    var input = new { declarativeKnowledge = TriangleKnowledge };

    using var response = await teacher.PostAsJsonAsync($"/courses/{resource}/build/ai/{action}", input, TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
  }

  [Fact]
  public async Task GetSummary_RestrictedCourse_ReturnsForbidden()
  {
    var scenario = await CourseEditorScenario.CreateAsync(factory, "restricted-ai", "admin@example.test");
    using var teacher = await factory.NewEditorAsync();

    using var summary = await teacher.GetAsync(scenario.CoursePath + "/summary", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Forbidden, summary.StatusCode);
  }

  [Fact]
  public async Task GenerateQuiz_EmptyKnowledge_ReturnsBadRequestWithoutCallingProvider()
  {
    using var teacher = await factory.NewEditorAsync();

    using var empty = await teacher.PostAsync($"/courses/algebra/{AppFactory.UnitId}/build/ai/generatequiz", null, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
  }

  [Fact]
  public async Task DeleteImage_ExistingCover_RequiresVerifiedAdminAndInvalidatesPublicCache()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(factory, "covered");
    var unit = await scenario.ReadUnitAsync();
    unit.HasImage = true;
    await scenario.Courses.UpdateUnitAsync(unit, token);
    var path = scenario.UnitPath + "/image";
    using var visitor = factory.NewClient();
    using var first = await visitor.GetAsync("/courses/public.json", token);
    using var unverified = factory.NewClient(Roles.Admin);
    using var denied = await unverified.DeleteAsync(path, token);
    Assert.Equal(HttpStatusCode.BadRequest, denied.StatusCode);
    Assert.True((await scenario.ReadUnitAsync()).HasImage);

    using var admin = await factory.NewEditorAsync(Roles.Admin);
    using var removed = await admin.DeleteAsync(path, token);

    Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
    Assert.False((await scenario.ReadUnitAsync()).HasImage);
    visitor.DefaultRequestHeaders.IfNoneMatch.Add(first.Headers.ETag);
    using var changed = await visitor.GetAsync("/courses/public.json", token);
    Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
    Assert.NotEqual(first.Headers.ETag, changed.Headers.ETag);
  }

  [Fact]
  public async Task GenerateImages_CourseMissing_ReturnsNotFound()
  {
    using var client = await factory.NewEditorAsync(Roles.Admin);
    using var response = await client.PostAsync("/courses/unknown/build/ai/generateimages", null, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }
}
