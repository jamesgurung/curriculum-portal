using static CurriculumPortal.Tests.Infrastructure.BonusQuizScenario;

namespace CurriculumPortal.Tests.Integration.BonusQuiz;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "BonusQuiz")]
public class BonusQuizTests
{
  [Theory]
  [InlineData(128, 0, 0)]
  [InlineData(128, 10, 2)]
  [InlineData(127, 10, 0)]
  public async Task GetAvailability_IneligibleWeekOrTooFewCurrentQuestions_HidesBonusQuiz(int answers, int completion, int bonus)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var service = await CreateAsync(answers, completion, bonus);

    Assert.Null(await service.GetAvailabilityAsync(Student, Now, cancellationToken));
    Assert.Null(await service.GetPageAsync(Student, Now, cancellationToken));
  }

  [Fact]
  public async Task SubmitAnswer_TwoCorrectAnswers_ResumesSameAttemptEnforcesCooldownAndAwardsXpOnce()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var service = await CreateAsync();
    var available = await service.GetAvailabilityAsync(Student, Now, cancellationToken);
    Assert.Equal((false, 2, 2), (available.InProgress, available.QuizXp, available.RemainingBonusXp));

    var start = await service.GetPageAsync(Student, Now, cancellationToken);
    var resumed = await service.GetPageAsync(Student, Now, cancellationToken);
    Assert.Equal(start.AttemptId, resumed.AttemptId);
    Assert.Equal(start.CurrentQuestion.QuestionText, resumed.CurrentQuestion.QuestionText);
    Assert.Equal(start.CurrentQuestion.Answers, resumed.CurrentQuestion.Answers);
    Assert.True((await service.GetAvailabilityAsync(Student, Now, cancellationToken)).InProgress);
    var first = new BonusQuizAnswerRequest
    {
      AttemptId = start.AttemptId, QuestionNumber = 1, Answer = Array.IndexOf(start.CurrentQuestion.Answers, "Right")
    };
    var intermediate = await service.SubmitAnswerAsync(Student, first, Now, cancellationToken);
    Assert.Equal(0, intermediate.NewlyAwardedXp);
    Assert.Equal(1, intermediate.CompletedQuestions);
    Assert.NotEqual(start.CurrentQuestion.QuestionText, intermediate.NextQuestion.QuestionText);
    Assert.Equal("science", intermediate.NextQuestion.CourseId);
    var second = new BonusQuizAnswerRequest
    {
      AttemptId = start.AttemptId, QuestionNumber = 2, Answer = Array.IndexOf(intermediate.NextQuestion.Answers, "Right")
    };
    await Assert.ThrowsAsync<TooManyRequestsException>(() => service.SubmitAnswerAsync(Student, second, Now.AddSeconds(4), cancellationToken));

    var result = await service.SubmitAnswerAsync(Student, second, Now.AddSeconds(5), cancellationToken);

    Assert.Equal(2, result.NewlyAwardedXp);
    Assert.Equal(140, result.Gamification.TotalXp);
    Assert.Equal(0, result.RemainingBonusXp);
    Assert.Null(result.NextQuestion);
    await Assert.ThrowsAsync<InvalidOperationException>(() => service.SubmitAnswerAsync(Student, second, Now.AddSeconds(10), cancellationToken));
    Assert.Null(await service.GetAvailabilityAsync(Student, Now, cancellationToken));
  }

  [Fact]
  public async Task SubmitAnswer_WrongAnswer_RestartsWithoutXpAndRejectsSupersededAttempt()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var service = await CreateAsync();
    var start = await service.GetPageAsync(Student, Now, cancellationToken);
    var wrong = new BonusQuizAnswerRequest
    {
      AttemptId = start.AttemptId, QuestionNumber = 1, Answer = Array.IndexOf(start.CurrentQuestion.Answers, "A")
    };

    var result = await service.SubmitAnswerAsync(Student, wrong, Now, cancellationToken);

    Assert.True(result.Restarted);
    Assert.NotEqual(start.AttemptId, result.AttemptId);
    Assert.Equal("Right", start.CurrentQuestion.Answers[result.CorrectAnswer]);
    Assert.Equal((0, 2), (result.CompletedQuestions, result.RemainingBonusXp));
    Assert.Equal(0, result.NewlyAwardedXp);
    await Assert.ThrowsAsync<InvalidOperationException>(() => service.SubmitAnswerAsync(Student, wrong, Now.AddSeconds(9), cancellationToken));
    var retry = new BonusQuizAnswerRequest
    {
      AttemptId = result.AttemptId, QuestionNumber = 1, Answer = Array.IndexOf(result.NextQuestion.Answers, "Right")
    };
    await Assert.ThrowsAsync<TooManyRequestsException>(() => service.SubmitAnswerAsync(Student, retry, Now.AddSeconds(8), cancellationToken));
    Assert.Equal(1, (await service.SubmitAnswerAsync(Student, retry, Now.AddSeconds(9), cancellationToken)).CompletedQuestions);
  }

  [Theory]
  [InlineData("invalid-json")]
  [InlineData("{}")]
  public async Task GetPage_CorruptSavedState_ReportsInvalidQuiz(string state)
  {
    var service = await CreateAsync(state: state);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetPageAsync(Student, Now, TestContext.Current.CancellationToken));

    Assert.Equal("The bonus quiz state is invalid.", error.Message);
  }
}
