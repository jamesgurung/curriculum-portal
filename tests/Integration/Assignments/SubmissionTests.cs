using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Assignments;

[Trait("Category", "Integration")]
[Trait("Feature", "Assignments")]
[Trait("Infrastructure", "InProcess")]
public class SubmissionTests
{
  [Fact]
  public async Task GetStudentAssignmentDetail_AnotherTabCreatedSubmission_ResumesWinningQuestionOrder()
  {
    var scenario = await AssignmentScenario.CreateAsync();
    await scenario.AddAssignmentAsync();
    var tables = (MemoryTableService)scenario.Storage.Tables;
    tables.BeforeNextWrite("submissions", () => scenario.AddSubmissionAsync("2,1230,0,0;1,0123,1,1", completed: 1));

    var detail = await scenario.DetailAsync();

    Assert.Equal(1, detail.CompletedQuestions);
    Assert.Equal(2, detail.CurrentQuestion.QuestionNumber);
    Assert.Equal("Correct", detail.CurrentQuestion.Answers[3]);
  }

  [Fact]
  public async Task SubmitStudentAssignmentAnswer_AnotherTabAnsweredFirst_PreservesNewerProgressAndRequestsRetry()
  {
    var scenario = await AssignmentScenario.CreateAsync();
    await scenario.AddAssignmentAsync();
    await scenario.AddSubmissionAsync("1,0123,0,0;2,0123,0,0");
    var tables = (MemoryTableService)scenario.Storage.Tables;
    tables.BeforeNextWrite("submissions", () => scenario.AnswerAsync(1, 0));

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.AnswerAsync(1, 3));

    Assert.Contains("updated by another request", error.Message);
    var detail = await scenario.DetailAsync();
    Assert.Equal(1, detail.CompletedQuestions);
    Assert.Equal(2, detail.CurrentQuestion.QuestionNumber);
  }

  [Fact]
  public async Task GetStudentAssignmentDetail_FirstVisit_CreatesAndRetainsQuestionOrder()
  {
    var scenario = await AssignmentScenario.CreateAsync();
    await scenario.AddAssignmentAsync();

    var first = await scenario.DetailAsync();
    var resumed = await scenario.DetailAsync();

    Assert.Equal("Monday 10 March", first.DueDateLabel);
    Assert.Equal(2, first.TotalQuestions);
    Assert.Equal(0, first.CompletedQuestions);
    Assert.False(first.IsComplete);
    Assert.InRange(first.CurrentQuestion.QuestionNumber, 1, 2);
    Assert.Equal($"Question {first.CurrentQuestion.QuestionNumber}", first.CurrentQuestion.QuestionText);
    Assert.Equal("Algebra", first.CurrentQuestion.UnitTitle);
    Assert.Equal(["Correct", "First distractor", "Second distractor", "Third distractor"], first.CurrentQuestion.Answers.Order(StringComparer.Ordinal));
    Assert.Equal(first.CurrentQuestion.QuestionNumber, resumed.CurrentQuestion.QuestionNumber);
    Assert.Equal(first.CurrentQuestion.Answers, resumed.CurrentQuestion.Answers);
  }

  [Theory]
  [InlineData(0, 0, "Question number must be at least 1.")]
  [InlineData(1, -1, "Answer must be between 0 and 3.")]
  [InlineData(1, 4, "Answer must be between 0 and 3.")]
  public async Task SubmitStudentAssignmentAnswer_InvalidInput_RejectsRequest(int question, int answer, string message)
  {
    var scenario = await AssignmentScenario.CreateAsync();

    var error = await Assert.ThrowsAsync<ArgumentException>(() => scenario.AnswerAsync(question, answer));

    Assert.Equal(message, error.Message);
  }

  [Theory]
  [InlineData(false, 3, 0)]
  [InlineData(true, 4, 2)]
  [InlineData(true, 3, 0)]
  public async Task GetStudentAssignmentDetail_UnavailableAssignment_ReturnsNull(bool exists, int keyStage, int questionCount)
  {
    var scenario = await AssignmentScenario.CreateAsync();
    scenario.Course.KeyStage = keyStage;
    if (exists) await scenario.AddAssignmentAsync(questionCount);

    Assert.Null(await scenario.DetailAsync());
    Assert.Null(await scenario.AnswerAsync(1, 0));
  }

  [Theory]
  [InlineData(0, 1)]
  [InlineData(3, 0)]
  public async Task SubmitStudentAssignmentAnswer_AnsweredQuestion_PersistsProgressAndPresentsNext(int answer, int completed)
  {
    var scenario = await AssignmentScenario.CreateAsync();
    await scenario.AddAssignmentAsync();
    await scenario.AddSubmissionAsync("1,0123,0,0;2,1230,0,0");

    var result = await scenario.AnswerAsync(1, answer);

    Assert.Equal(0, result.CorrectAnswer);
    Assert.Equal(completed, result.CompletedQuestions);
    Assert.Equal(2, result.TotalQuestions);
    Assert.Equal(2, result.NextQuestion.QuestionNumber);
    Assert.Equal("Correct", result.NextQuestion.Answers[3]);
    Assert.Null(result.NewlyAwardedXp);
    var row = (await scenario.Storage.Tables.GetTableClient("submissions")
      .GetEntityAsync<AssignmentSubmissionEntity>(AssignmentScenario.DueDateKey, "000012_08_maths", cancellationToken: TestContext.Current.CancellationToken)).Value;
    Assert.Equal(completed, row.Completed);
    Assert.Null(row.CompletedAt);
    var retry = row.Progress.Split(';')[1].Split(',');
    Assert.Equal("1", retry[2]);
    Assert.Equal(completed.ToString(), retry[3]);
    if (completed == 0) Assert.NotEqual("0123", retry[1]);
  }

  [Fact]
  public async Task SubmitStudentAssignmentAnswer_FinalCorrectAnswer_RecordsCompletionAndEndsQuiz()
  {
    var scenario = await AssignmentScenario.CreateAsync();
    await scenario.AddAssignmentAsync(1);
    await scenario.AddSubmissionAsync("1,1230,1,0");

    var result = await scenario.AnswerAsync(1, 3);

    Assert.Equal(3, result.CorrectAnswer);
    Assert.Equal(1, result.CompletedQuestions);
    Assert.Null(result.NextQuestion);
    Assert.Equal(0, result.NewlyAwardedXp);
    var row = (await scenario.Storage.Tables.GetTableClient("submissions")
      .GetEntityAsync<AssignmentSubmissionEntity>(AssignmentScenario.DueDateKey, "000012_08_maths", cancellationToken: TestContext.Current.CancellationToken)).Value;
    Assert.NotNull(row.CompletedAt);
    Assert.Equal(TimeSpan.FromSeconds(5), row.LockedUntil - row.CompletedAt.Value);
    var detail = await scenario.DetailAsync();
    Assert.True(detail.IsComplete);
    Assert.Null(detail.CurrentQuestion);
  }

  [Fact]
  public async Task SubmitStudentAssignmentAnswer_WrongAnswer_RequeuesAfterTwoQuestionsAndUnlocksAtDeadline()
  {
    var scenario = await AssignmentScenario.CreateAsync();
    await scenario.AddAssignmentAsync(3);
    await scenario.AddSubmissionAsync("1,0123,0,0;2,0123,0,0;3,0123,0,0");

    var first = await scenario.AnswerAsync(1, 1);
    Assert.Equal(2, first.NextQuestion.QuestionNumber);
    scenario.Clock.Advance(TimeSpan.FromSeconds(9) - TimeSpan.FromTicks(1));
    await Assert.ThrowsAsync<TooManyRequestsException>(() => scenario.AnswerAsync(2, 0));

    scenario.Clock.Advance(TimeSpan.FromTicks(1));
    var second = await scenario.AnswerAsync(2, 0);
    Assert.Equal(3, second.NextQuestion.QuestionNumber);
    scenario.Clock.Advance(TimeSpan.FromSeconds(5));
    var third = await scenario.AnswerAsync(3, 0);
    Assert.Equal(2, third.CompletedQuestions);
    Assert.Equal(1, third.NextQuestion.QuestionNumber);
  }

  [Fact]
  public async Task SubmitStudentAssignmentAnswer_ActiveLock_RejectsAnswerAndPreservesProgress()
  {
    var scenario = await AssignmentScenario.CreateAsync();
    await scenario.AddAssignmentAsync(1);
    await scenario.AddSubmissionAsync("1,0123,0,0", locked: true);

    await Assert.ThrowsAsync<TooManyRequestsException>(() => scenario.AnswerAsync(1, 0));

    Assert.Equal(0, (await scenario.DetailAsync()).CompletedQuestions);
  }

  [Theory]
  [InlineData("1,0123,0,0;2,0123,0,0", 2, "This is not the current question.")]
  [InlineData("1,0123,1,1;2,0123,1,1", 1, "This assignment has already been completed.")]
  [InlineData("1,0012,0,0;2,0123,0,0", 1, "Assignment progress is invalid.")]
  [InlineData("1,0123,1,1;2,0123,0,0", 2, "Assignment progress is invalid.")]
  [InlineData("1,0123,0,0;1,0123,0,0", 1, "Assignment progress does not match question count.")]
  public async Task SubmitStudentAssignmentAnswer_UnusableQueue_ExplainsFailure(string progress, int question, string message)
  {
    var scenario = await AssignmentScenario.CreateAsync();
    await scenario.AddAssignmentAsync();
    await scenario.AddSubmissionAsync(progress);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.AnswerAsync(question, 0));

    Assert.Equal(message, error.Message);
  }
}
