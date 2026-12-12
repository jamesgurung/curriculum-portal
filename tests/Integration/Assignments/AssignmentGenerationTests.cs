using Azure;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Assignments;

[Trait("Category", "Integration")]
[Trait("Feature", "Assignments")]
[Trait("Infrastructure", "InProcess")]
public class AssignmentGenerationTests
{
  [Fact]
  public async Task GenerateAssignments_EquivalentQuestionUsedPreviously_PrefersUnusedMaterial()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await AssignmentScenario.CreateAsync();
    scenario.Course.AssignmentLength = 1;
    await scenario.Courses.UpdateCourseAsync(scenario.Course, token);
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = "maths", RowKey = "algebra", YearGroup = 8, Term = "Autumn", Title = "Algebra"
    }, token);
    await scenario.Courses.UploadBlobAsync("algebra", new QuestionBank
    {
      Questions = [new() { Question = "  QUESTION 1  ", CorrectAnswer = "One" }, new() { Question = "New question", CorrectAnswer = "Two" }]
    }, token);
    await scenario.AddAssignmentAsync(1);

    await scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate.AddDays(7), token);

    var stored = await scenario.Storage.Tables.GetTableClient("questions")
      .GetEntityAsync<AssignmentQuestionEntity>("2025-03-17", "08_maths_000", cancellationToken: token);
    Assert.Equal("New question", stored.Value.Question);
    Assert.Equal("Two", stored.Value.CorrectAnswer);
  }

  [Theory]
  [InlineData("2025-03-03", "2025-03-03")]
  [InlineData("2025-03-10", "2025-03-31")]
  [InlineData("2025-03-17", "2025-03-31")]
  [InlineData("2025-03-24", "2025-03-31")]
  [InlineData("2025-03-31", "2025-03-31")]
  public async Task ResolveDueDate_HolidayBoundaries_RollsForwardByWholeWeeks(string candidate, string expected)
  {
    var scenario = await AssignmentScenario.CreateAsync(holidays: "Start,End\n2025-03-10,2025-03-17\n2025-03-24,2025-03-24\n");

    Assert.Equal(DateOnly.ParseExact(expected, "yyyy-MM-dd"), scenario.Service.ResolveDueDate(DateOnly.ParseExact(candidate, "yyyy-MM-dd")));
  }

  [Fact]
  public async Task GenerateAssignments_NonMonday_RejectsDeadline()
  {
    var scenario = await AssignmentScenario.CreateAsync();

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate.AddDays(1), TestContext.Current.CancellationToken));

    Assert.Equal("Assignments must be due on Mondays", error.Message);
  }

  [Theory]
  [InlineData(1)]
  [InlineData(2)]
  public async Task GenerateAssignments_PreviousQuestionWriteFailed_RegeneratesUsableQuiz(int currentCourseLength)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await AssignmentScenario.CreateAsync();
    scenario.Course.AssignmentLength = currentCourseLength;
    await scenario.Courses.UpdateCourseAsync(scenario.Course, cancellationToken);
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = "maths", RowKey = "fractions", YearGroup = 8, Term = "Autumn", Title = "Fractions"
    }, cancellationToken);
    await scenario.Courses.UploadBlobAsync("fractions", new QuestionBank
    {
      Questions = [new() { Question = "Half of eight?", CorrectAnswer = "4", IncorrectAnswer1 = "1", IncorrectAnswer2 = "2", IncorrectAnswer3 = "3" }]
    }, cancellationToken);
    // Generation commits this row before it submits the questions transaction.
    await scenario.Storage.Tables.GetTableClient("assignments").AddEntityAsync(new AssignmentEntity
    {
      PartitionKey = AssignmentScenario.DueDateKey, RowKey = "08_maths", Length = 1
    }, cancellationToken);

    var generated = await scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate, cancellationToken);

    Assert.Equal("08Ma", Assert.Single(generated));
    var detail = await scenario.DetailAsync();
    Assert.NotNull(detail);
    Assert.Equal("Half of eight?", detail.CurrentQuestion.QuestionText);
  }

  [Theory]
  [InlineData(null)]
  [InlineData(0)]
  [InlineData(2)]
  public async Task GenerateAssignments_UnrepairableQuiz_SkipsItAndExcludesItFromStudentWork(int? existingQuestion)
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CreateGenerationScenarioAsync(token);
    await scenario.Storage.Tables.GetTableClient("assignments").AddEntityAsync(new AssignmentEntity
    {
      PartitionKey = AssignmentScenario.DueDateKey, RowKey = "08_maths", Length = 2
    }, token);
    var questions = scenario.Storage.Tables.GetTableClient("questions");
    if (existingQuestion.HasValue)
    {
      await questions.AddEntityAsync(new AssignmentQuestionEntity
      {
        PartitionKey = AssignmentScenario.DueDateKey, RowKey = $"08_maths_{existingQuestion.Value:D3}"
      }, token);
    }
    else
    {
      await scenario.Courses.UploadBlobAsync("algebra", new QuestionBank { Questions = [new() { Question = "First" }] }, token);
    }
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = "maths", RowKey = "geometry", YearGroup = 9, Term = "Autumn", Title = "Geometry"
    }, token);
    await scenario.Courses.UploadBlobAsync("geometry", new QuestionBank { Questions = [new() { Question = "Third" }] }, token);

    var generated = await scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate, token);

    Assert.Equal("09Ma", Assert.Single(generated));
    var stored = await questions.QueryAsync<AssignmentQuestionEntity>(cancellationToken: token).ToListAsync(token);
    Assert.Equal(existingQuestion.HasValue ? [existingQuestion.Value] : Array.Empty<int>(),
      stored.Where(q => q.YearGroup == 8).Select(q => q.QuestionNumber));
    var dashboard = await scenario.Service.GetStudentAssignmentsAsync(scenario.Student);
    Assert.Empty(dashboard.ToDo);
    Assert.Empty(dashboard.Past);
    Assert.Null(await scenario.DetailAsync());
  }

  [Theory]
  [InlineData("assignments")]
  [InlineData("questions")]
  public async Task GenerateAssignments_AnotherWriterFinishesFirst_PreservesWinningQuiz(string table)
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CreateGenerationScenarioAsync(token);
    var tables = (MemoryTableService)scenario.Storage.Tables;
    tables.BeforeNextWrite(table, () => table == "assignments"
      ? scenario.AddAssignmentAsync()
      : AddCompetingQuestionsAsync(scenario, 1, token));

    var generated = await scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate, token);

    Assert.Equal("08Ma", Assert.Single(generated));
    var questions = await tables.GetTableClient("questions").QueryAsync<AssignmentQuestionEntity>(cancellationToken: token).ToListAsync();
    Assert.Equal(["Question 1", "Question 2"], questions.Select(q => q.Question));
  }

  [Fact]
  public async Task GenerateAssignments_AnotherWriterCreatesHeaderOnly_UsesStoredLength()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CreateGenerationScenarioAsync(token);
    var tables = (MemoryTableService)scenario.Storage.Tables;
    tables.BeforeNextWrite("assignments", () => tables.GetTableClient("assignments").AddEntityAsync(new AssignmentEntity
    {
      PartitionKey = AssignmentScenario.DueDateKey, RowKey = "08_maths", Length = 1
    }, token));

    var generated = await scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate, token);

    Assert.Equal("08Ma", Assert.Single(generated));
    Assert.Single(await tables.GetTableClient("questions").QueryAsync<AssignmentQuestionEntity>(cancellationToken: token).ToListAsync());
  }

  [Fact]
  public async Task GenerateAssignments_CompetingQuestionsHaveWrongKeys_RejectsIncompleteQuiz()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CreateGenerationScenarioAsync(token);
    var tables = (MemoryTableService)scenario.Storage.Tables;
    tables.BeforeNextWrite("questions", () => AddCompetingQuestionsAsync(scenario, 2, token));

    var error = await Assert.ThrowsAsync<RequestFailedException>(() => scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate, token));

    Assert.Equal("EntityAlreadyExists", error.ErrorCode);
  }

  [Fact]
  public async Task GenerateAssignments_UnrelatedConflictAfterCompetingWrite_PropagatesFailure()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CreateGenerationScenarioAsync(token);
    var tables = (MemoryTableService)scenario.Storage.Tables;
    var failure = new RequestFailedException(409, "Table is being deleted", "TableBeingDeleted", null);
    tables.BeforeNextWrite("questions", async () =>
    {
      await AddCompetingQuestionsAsync(scenario, 1, token);
      throw failure;
    });

    var error = await Assert.ThrowsAsync<RequestFailedException>(() => scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate, token));

    Assert.Same(failure, error);
  }

  private static async Task<AssignmentScenario> CreateGenerationScenarioAsync(CancellationToken token)
  {
    var scenario = await AssignmentScenario.CreateAsync();
    await scenario.Courses.UpdateCourseAsync(scenario.Course, token);
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = "maths", RowKey = "algebra", YearGroup = 8, Term = "Autumn", Title = "Algebra"
    }, token);
    await scenario.Courses.UploadBlobAsync("algebra", new QuestionBank
    {
      Questions = [new() { Question = "First" }, new() { Question = "Second" }]
    }, token);
    return scenario;
  }

  private static async Task AddCompetingQuestionsAsync(AssignmentScenario scenario, int secondIndex, CancellationToken token)
  {
    var questions = scenario.Storage.Tables.GetTableClient("questions");
    foreach (var index in new[] { 0, secondIndex })
    {
      await questions.AddEntityAsync(new AssignmentQuestionEntity
      {
        PartitionKey = AssignmentScenario.DueDateKey, RowKey = $"08_maths_{index:D3}", Question = $"Question {index + 1}"
      }, token);
    }
  }

  [Theory]
  [InlineData(1, "Autumn", true)]
  [InlineData(2, "Autumn", false)]
  [InlineData(1, "Spring", false)]
  [InlineData(1, "Summer", false)]
  [InlineData(0, "Autumn", false)]
  public async Task GenerateAssignments_EligibleDistinctQuestions_CreatesOnlyFullQuizzes(int length, string term, bool expected)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await AssignmentScenario.CreateAsync();
    scenario.Course.AssignmentLength = length;
    await scenario.Courses.UpdateCourseAsync(scenario.Course, cancellationToken);
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = "maths", RowKey = "fractions", YearGroup = 8, Term = term, Title = "Fractions"
    }, cancellationToken);
    await scenario.Courses.UploadBlobAsync("fractions", new QuestionBank
    {
      Questions =
      [
        new() { Question = "Half of eight?", CorrectAnswer = "4", IncorrectAnswer1 = "1", IncorrectAnswer2 = "2", IncorrectAnswer3 = "3" },
        new() { Question = " half OF eight? ", CorrectAnswer = "4" }
      ]
    }, cancellationToken);

    var generated = await scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate, cancellationToken);
    var questions = await scenario.Storage.Tables.GetTableClient("questions").QueryAsync<AssignmentQuestionEntity>(cancellationToken: cancellationToken).ToListAsync();
    var assignments = await scenario.Storage.Tables.GetTableClient("assignments").QueryAsync<AssignmentEntity>(cancellationToken: cancellationToken).ToListAsync();

    if (expected)
    {
      Assert.Equal("08Ma", Assert.Single(generated));
      Assert.Equal(length, Assert.Single(assignments).Length);
      var question = Assert.Single(questions);
      Assert.Equal("Half of eight?", question.Question);
      Assert.Equal("4", question.CorrectAnswer);
      Assert.Equal("fractions", question.UnitId);
      Assert.Equal("Fractions", question.UnitTitle);
      var repeated = await scenario.Service.GenerateAssignmentsAsync(AssignmentScenario.DueDate, cancellationToken);
      Assert.Equal("08Ma", Assert.Single(repeated));
      Assert.Single(await scenario.Storage.Tables.GetTableClient("questions").QueryAsync<AssignmentQuestionEntity>(cancellationToken: cancellationToken).ToListAsync());
    }
    else
    {
      Assert.Empty(generated);
      Assert.Empty(assignments);
      Assert.Empty(questions);
    }
  }
}
