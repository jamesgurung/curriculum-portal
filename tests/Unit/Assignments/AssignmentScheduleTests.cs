using System.Globalization;

namespace CurriculumPortal.Tests.Unit.Assignments;

[Trait("Category", "Unit")]
[Trait("Feature", "Assignments")]
public class AssignmentScheduleTests
{
  [Theory]
  [InlineData("2025-01-06T08:04:59Z", "2025-01-06T08:05:00Z")]
  [InlineData("2025-01-06T08:05:00Z", "2025-01-13T08:05:00Z")]
  [InlineData("2025-03-24T08:06:00Z", "2025-03-31T07:05:00Z")]
  [InlineData("2025-07-06T23:30:00Z", "2025-07-07T07:05:00Z")]
  [InlineData("2025-10-20T07:05:00Z", "2025-10-27T08:05:00Z")]
  public void GetNextRunUtc_AroundMondayAndClockChanges_KeepsUkSchedule(string now, string next)
  {
    var utcNow = DateTimeOffset.Parse(now, CultureInfo.InvariantCulture).UtcDateTime;
    var expected = DateTimeOffset.Parse(next, CultureInfo.InvariantCulture).UtcDateTime;

    Assert.Equal(expected, AssignmentAutomationService.GetNextRunUtc(utcNow));
  }
}
