namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class BonusQuizScenario
{
  public static readonly DateTimeOffset Now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
  public static User Student => new() { Id = 7, Classes = ["7A/Sc1"] };

  public static async Task<BonusQuizService> CreateAsync(int answers = 128, int completion = 10, int bonus = 0, string state = "")
  {
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.AddCourseAsync();
    await scenario.AddLedgerRowAsync("2026-11-02", answers: answers, completion: completion, bonus: bonus,
      completedKeys: """["07_science"]""", state: state);
    var questions = scenario.Storage.Tables.GetTableClient("questions");
    foreach (var key in new[] { "07_science_01", "07_science_02", "07_history_01" })
    {
      await questions.AddEntityAsync(new AssignmentQuestionEntity
      {
        PartitionKey = "2026-11-02", RowKey = key, Question = key, UnitId = "energy", UnitTitle = "Energy",
        CorrectAnswer = "Right", IncorrectAnswer1 = "A", IncorrectAnswer2 = "B", IncorrectAnswer3 = "C"
      });
    }

    return new(scenario.Storage.Tables, scenario.Courses, scenario.CreateXpService());
  }
}
