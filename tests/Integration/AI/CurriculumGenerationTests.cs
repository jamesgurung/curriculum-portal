using System.Text.Json;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.AI;

[Trait("Category", "Integration")]
[Trait("Feature", "AI")]
[Trait("Infrastructure", "InProcess")]
public class CurriculumGenerationTests
{
  [Theory]
  [InlineData(9, 2, 2)]
  [InlineData(9, 1, 0)]
  [InlineData(10, 2, 0)]
  public async Task CreateQuizQuestions_UnitOutsideGenerationCriteria_LeavesUnitAndQuestionBankUntouched(int year, int knowledge, int quiz)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var curriculum = await CurriculumScenario.CreateAsync();
    await curriculum.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "unit", YearGroup = year,
      KeyKnowledgeStatus = knowledge, RevisionQuizStatus = quiz }, cancellationToken);
    await curriculum.Courses.UploadBlobAsync("unit", new KeyKnowledge { DeclarativeKnowledge = ["Voltage is measured in volts."] }, cancellationToken);
    using var scenario = new AIScenario(courses: curriculum.Courses);
    Assert.Equal(0, await scenario.AI.CreateQuizQuestionsAsync(TestContext.Current.CancellationToken));
    Assert.Equal(quiz, (await curriculum.Courses.TryGetUnitAsync("science", "unit", cancellationToken)).RevisionQuizStatus);
    Assert.Empty((await curriculum.Courses.GetBlobAsync<QuestionBank>("unit", cancellationToken)).Questions);
  }

  [Fact]
  public async Task SummariseCourse_MixedKnowledgeStatuses_IncludesOnlyCompletedUnitsAndTheirKnowledge()
  {
    var curriculum = await CurriculumScenario.CreateAsync();
    await curriculum.Courses.UploadBlobAsync("ready", new KeyKnowledge
    {
      DeclarativeKnowledge = ["Copper conducts electricity."], ProceduralKnowledge = ["Read an ammeter."]
    }, TestContext.Current.CancellationToken);
    using var scenario = new AIScenario(courses: curriculum.Courses);
    var summary = await scenario.AI.SummariseCourseAsync(new() { Name = "Physics", Intent = "Explain change", Specification = "KS3" }, [
      new() { RowKey = "ready", Title = "Circuits", YearGroup = 7, Term = "Autumn", KeyKnowledgeStatus = 2, WhyThis = "Connect ideas" },
      new() { RowKey = "draft", Title = "Electromagnetism", KeyKnowledgeStatus = 1 }
    ], TestContext.Current.CancellationToken);
    Assert.StartsWith("# Physics", summary);
    Assert.Contains("Explain change", summary);
    Assert.Contains("KS3", summary);
    Assert.Contains("Circuits (Year 7 Autumn Term)", summary);
    Assert.Contains("Connect ideas", summary);
    Assert.Contains("- Copper conducts electricity.", summary);
    Assert.Contains("- Read an ammeter.", summary);
    Assert.DoesNotContain("Electromagnetism", summary);
  }

  [Fact]
  public async Task GenerateMissingImages_AllCoversAlreadyPresent_ReportsZeroWork()
  {
    var curriculum = await CurriculumScenario.CreateAsync();
    await curriculum.AddCourseAsync();
    await curriculum.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "unit", HasImage = true }, TestContext.Current.CancellationToken);
    using var scenario = new AIScenario(courses: curriculum.Courses);
    var progress = new List<(int, int)>();
    var result = JsonSerializer.SerializeToElement(await scenario.AI.GenerateMissingImagesAsync(
      (done, total) => progress.Add((done, total)), TestContext.Current.CancellationToken));
    Assert.Equal((0, 0), Assert.Single(progress));
    Assert.Equal(0, result.GetProperty("generated").GetInt32());
    Assert.Empty(result.GetProperty("images").EnumerateArray());
    Assert.Empty(result.GetProperty("failures").EnumerateArray());
  }
}
