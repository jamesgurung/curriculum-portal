namespace CurriculumPortal.Tests.Unit.BehaviourRecords;

[Trait("Category", "Unit")]
[Trait("Feature", "BehaviourRecords")]
public class DisabledBehaviourTests
{
  [Theory]
  [InlineData(0, 0)]
  [InlineData(1, 0)]
  [InlineData(0, 2)]
  [InlineData(2, 2)]
  public async Task IssueBehaviours_ProviderDisabled_ReportsZeroAwardsAndPenalties(int positive, int negative)
  {
    var service = new NoOpBehaviourRecordService();
    var awards = Enumerable.Range(1, positive).Select(id => new User { Id = id }).ToList();
    var penalties = Enumerable.Range(10, negative).Select(id => new User { Id = id }).ToList();

    var counts = await service.IssueBehavioursAsync(new() { ["KS3"] = awards }, new() { ["KS3"] = penalties });

    Assert.Equal((0, 0), counts);
  }
}
