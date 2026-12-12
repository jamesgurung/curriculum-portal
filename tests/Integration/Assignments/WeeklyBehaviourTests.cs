using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Assignments;

[Trait("Category", "Integration")]
[Trait("Feature", "Assignments")]
[Trait("Infrastructure", "InProcess")]
public class WeeklyBehaviourTests
{
  [Theory]
  [InlineData(49, false, false, true)]
  [InlineData(50, false, false, false)]
  [InlineData(51, false, false, false)]
  [InlineData(79, false, false, false)]
  [InlineData(80, false, true, false)]
  [InlineData(81, false, true, false)]
  [InlineData(49, true, false, false)]
  [InlineData(80, true, true, false)]
  public async Task IssueBehaviours_CompletionRateAndListedExemption_IssuesEligibleKs3Records(int percent, bool listed,
    bool positive, bool negative)
  {
    var records = new WeeklyBehaviourScenario();

    await records.RunAsync(8, 5, percent, listed, TestContext.Current.CancellationToken);

    Assert.Equal(positive ? [("KS3", 17), ("KS3", 19)] : new[] { ("KS3", 19) }, records.Positive.OrderBy(r => r.Student));
    Assert.Equal(negative ? new[] { ("KS3", 17) } : [], records.Negative);
  }

  [Theory]
  [InlineData(11, 3, true)]
  [InlineData(11, 4, false)]
  [InlineData(11, 8, false)]
  [InlineData(11, 9, true)]
  [InlineData(13, 4, false)]
  [InlineData(13, 8, false)]
  [InlineData(10, 4, true)]
  [InlineData(12, 8, true)]
  public async Task IssueBehaviours_ExamYearAndMonth_ExemptsOnlyNegativeSubjectRecords(int yearGroup, int month, bool negative)
  {
    var records = new WeeklyBehaviourScenario();

    await records.RunAsync(yearGroup, month, 49, false, TestContext.Current.CancellationToken);

    Assert.Equal(new[] { ("Ma", 19) }, records.Positive);
    Assert.Equal(negative ? new[] { ("Ma", 17) } : [], records.Negative);
  }
}
