using System.Text.Json;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.AI;

[Trait("Category", "Integration")]
[Trait("Feature", "AI")]
public class ContentGenerationTests(OpenAIEndpoint endpoint) : IClassFixture<OpenAIEndpoint>
{
  [Fact]
  public async Task ImportTextAssessment_StructuredResponse_PreservesSectionQuestionsAndMarks()
  {
    using var scenario = new AIScenario(endpoint.RespondWith("""
      {"sections":[{"title":"Recap","questions":[{"question":"State the unit of current.","marks":1,"markScheme":"ampere","lines":1}]}]}
      """));
    var assessment = await scenario.AI.ImportTextAssessmentAsync("Recap: State the unit of current. (1)", TestContext.Current.CancellationToken);

    var section = Assert.Single(assessment.Sections);
    Assert.Equal("Recap", section.Title);
    var question = Assert.Single(section.Questions);
    Assert.Equal(("State the unit of current.", 1, "ampere", (int?)1), (question.Question, question.Marks, question.MarkScheme, question.Lines));
  }

  [Fact]
  public async Task GenerateQuestions_MixedQuestionTypes_ProducesUsableAnswersAndMarkSchemes()
  {
    using var scenario = new AIScenario(endpoint.RespondWith("""
      {"multipleChoiceQuestions":[{"question":"Which is a conductor?","correctAnswer":"copper","wrongAnswers":["wood","rubber","glass"]}],
       "shortAnswerQuestions":[{"question":"State the unit of current.","answer":"ampere"}]}
      """));
    var questions = await scenario.AI.GenerateQuestionsAsync(new()
    {
      MultipleChoiceCount = 1, ShortAnswerCount = 1, DeclarativeKnowledge = ["Copper conducts electricity."]
    }, TestContext.Current.CancellationToken);

    Assert.Collection(questions, multipleChoice =>
    {
      Assert.Equal("Which is a conductor?", multipleChoice.Question);
      Assert.Equal(1, multipleChoice.Marks);
      Assert.Equal(["copper", "glass", "rubber", "wood"], multipleChoice.Answers.Order(StringComparer.Ordinal));
      var correctIndex = "abcd".IndexOf(Assert.Single(multipleChoice.MarkScheme));
      Assert.InRange(correctIndex, 0, 3);
      Assert.Equal("copper", multipleChoice.Answers[correctIndex]);
    }, shortAnswer =>
    {
      Assert.Equal(("State the unit of current.", "ampere", 1, (int?)1),
        (shortAnswer.Question, shortAnswer.MarkScheme, shortAnswer.Marks, shortAnswer.Lines));
    });
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task GenerateKnowledge_NewOrEnhancedContent_ReturnsBothKnowledgeLists(bool enhance)
  {
    using var scenario = new AIScenario(endpoint.RespondWith("""
      {"declarativeKnowledge":["Current is measured in amperes."],"proceduralKnowledge":["Read an ammeter."]}
      """));
    var cancellation = TestContext.Current.CancellationToken;
    var knowledge = enhance
      ? await scenario.AI.EnhanceKeyKnowledgeAsync(new(), new(), [], new() { Feedback = ["Include the unit of current."] }, cancellation)
      : await scenario.AI.GenerateKeyKnowledgeAsync("Current and ammeters", cancellation);

    Assert.Equal("Current is measured in amperes.", Assert.Single(knowledge.DeclarativeKnowledge));
    Assert.Equal("Read an ammeter.", Assert.Single(knowledge.ProceduralKnowledge));
  }

  [Fact]
  public async Task GenerateMarkScheme_MathsShortAnswer_ReturnsTheProviderMarkScheme()
  {
    using var scenario = new AIScenario(endpoint.RespondWith("""{"markScheme":"A1: 4"}"""));
    var markScheme = await scenario.AI.GenerateMarkSchemeAsync("mathematics", new() { Question = "What is 2 + 2?", Marks = 1 },
      TestContext.Current.CancellationToken);
    Assert.Equal("A1: 4", markScheme);
  }

  [Theory]
  [InlineData("not json")]
  [InlineData("""{"rationales":{}}""")]
  [InlineData("""{"rationales":[{"unitId":"a","whyThis":" ","whyNow":"Now"}]}""")]
  [InlineData("""{"rationales":[{"unitId":"a","whyThis":"This","whyNow":"Now","extra":1}]}""")]
  public async Task EnhanceCourseRationales_InvalidProviderOutput_RejectsTheResponse(string output)
  {
    var curriculum = await CurriculumScenario.CreateAsync();
    using var scenario = new AIScenario(endpoint.RespondWith(output), curriculum.Courses);
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.AI.EnhanceCourseRationalesAsync(
      new(), [new() { RowKey = "a" }], TestContext.Current.CancellationToken));
    Assert.Contains("invalid unit rationale response", error.Message);
  }

  [Fact]
  public async Task EnhanceCourseRationales_ValidProviderOutput_ReturnsTrimmedTextForTheUnit()
  {
    var curriculum = await CurriculumScenario.CreateAsync();
    using var scenario = new AIScenario(endpoint.RespondWith("""{"rationales":[{"unitId":"a","whyThis":" Learn circuits. ","whyNow":" Build on energy. "}]}"""),
      curriculum.Courses);
    var rationales = await scenario.AI.EnhanceCourseRationalesAsync(new(), [new() { RowKey = "a" }], TestContext.Current.CancellationToken);
    var result = Assert.Single(rationales);
    Assert.Equal(("a", "Learn circuits.", "Build on energy."), (result.UnitId, result.WhyThis, result.WhyNow));
  }

  [Fact]
  public async Task CreateQuizQuestions_EligibleUnit_PersistsReviewedQuizAndMarksUnitComplete()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var curriculum = await CurriculumScenario.CreateAsync();
    await curriculum.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "a", YearGroup = 9, KeyKnowledgeStatus = 2 }, cancellationToken);
    await curriculum.Courses.UploadBlobAsync("a", new KeyKnowledge { DeclarativeKnowledge = ["A coulomb measures charge."] }, cancellationToken);
    var calls = 0;
    var script = endpoint.RespondWith(request =>
    {
      var question = Interlocked.Increment(ref calls) == 1 ? "Draft question" : "Which unit measures charge?";
      return Task.FromResult(JsonSerializer.Serialize(new { questions = new[] { new { question, correctAnswer = "coulomb",
        incorrectAnswer1 = "ampere", incorrectAnswer2 = "volt", incorrectAnswer3 = "ohm" } } }));
    }, calls: 2);
    using var scenario = new AIScenario(script, curriculum.Courses);
    Assert.Equal(1, await scenario.AI.CreateQuizQuestionsAsync(TestContext.Current.CancellationToken));
    Assert.Equal(2, calls);
    var saved = Assert.Single((await curriculum.Courses.GetBlobAsync<QuestionBank>("a", cancellationToken)).Questions);
    Assert.Equal("Which unit measures charge?", saved.Question);
    var recap = Assert.Single((await curriculum.Courses.GetBlobAsync<KeyKnowledge>("a", cancellationToken)).RevisionQuiz);
    Assert.Equal((saved.Question, "coulomb", "ampere"), (recap.Question, recap.CorrectAnswer, recap.IncorrectAnswer));
    Assert.Equal(2, (await curriculum.Courses.TryGetUnitAsync("science", "a", cancellationToken)).RevisionQuizStatus);
  }
}
