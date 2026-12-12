namespace CurriculumPortal.Tests.Unit.Assignments;

[Trait("Category", "Unit")]
[Trait("Feature", "Assignments")]
public class AssignmentClassTests
{
  [Theory]
  [InlineData("2026-07-31", "09ma", "9X/Ma1")]
  [InlineData("2026-08-01", "10MA", "9X/Ma1")]
  [InlineData("2025-07-31", "08Ma", "9X/Ma1")]
  [InlineData("2026-08-01", "09Ma", null)]
  [InlineData("2026-07-31", "09Fr", null)]
  public void FindMatchingClassName_AssignmentCohortAndSubject_ReturnsFirstMatchingClass(string due, string key, string expected)
  {
    var classes = new[] { "", "9X", "9X/M", "9X/En1", " 9X/Ma1 ", "9Y/Ma2" };

    var result = classes.FindMatchingClassName(key, DateOnly.ParseExact(due, "yyyy-MM-dd"), new DateOnly(2026, 7, 31));

    Assert.Equal(expected, result);
  }
}
