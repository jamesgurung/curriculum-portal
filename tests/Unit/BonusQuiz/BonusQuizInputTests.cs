using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Unit.BonusQuiz;

[Trait("Category", "Unit")]
[Trait("Feature", "BonusQuiz")]
public class BonusQuizInputTests
{
  [Theory]
  [InlineData(0, 0, "Question number must be at least 1.")]
  [InlineData(1, -1, "Answer must be between 0 and 3.")]
  [InlineData(1, 4, "Answer must be between 0 and 3.")]
  public async Task SubmitAnswer_InvalidQuestionOrAnswer_ExplainsInputRange(int question, int answer, string expected)
  {
    var service = new BonusQuizService(new TestStorage().Tables, null, null);
    var request = new BonusQuizAnswerRequest { AttemptId = "attempt", QuestionNumber = question, Answer = answer };

    var error = await Assert.ThrowsAsync<ArgumentException>(() => service.SubmitAnswerAsync(new User(), request, DateTimeOffset.UnixEpoch, TestContext.Current.CancellationToken));

    Assert.Equal(expected, error.Message);
  }
}
