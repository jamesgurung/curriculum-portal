using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.ExperiencePoints;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "ExperiencePoints")]
public class XpServiceTests
{
  [Theory]
  [InlineData(0, "Novice", "Apprentice", 0, 100)]
  [InlineData(99, "Novice", "Apprentice", 99, 100)]
  [InlineData(100, "Apprentice", "Practitioner", 0, 200)]
  [InlineData(14999, "Transcendent", "Immortal", 2399, 2400)]
  [InlineData(15000, "Immortal", null, 0, 0)]
  public async Task GetProgress_RankThreshold_ReturnsRankAndDistanceThroughRank(int xp, string rank, string next, int progress, int span)
  {
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.AddLedgerRowAsync("2026-10-05", answers: xp);
    await scenario.AddLedgerRowAsync("2026-10-05", answers: 500, studentKey: "000008");

    var result = await scenario.CreateXpService().GetProgressAsync(7, new DateTimeOffset(2026, 10, 4, 12, 0, 0, TimeSpan.Zero), TestContext.Current.CancellationToken);

    Assert.Equal((xp, rank, next, progress, span), (result.TotalXp, result.CurrentRank, result.NextRank, result.RankProgressXp, result.RankSpanXp));
  }

  [Theory]
  [InlineData(0, 2)]
  [InlineData(1, 0)]
  public async Task GetProgress_IncompleteWeek_ResetsStreakOnlyAfterBritishDeadline(int secondsAfterDeadline, int currentStreak)
  {
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.AddLedgerRowAsync("2026-10-05", completion: 10);
    await scenario.AddLedgerRowAsync("2026-10-12", completion: 20);
    await scenario.AddLedgerRowAsync("2026-10-19");
    var now = new DateTimeOffset(2026, 10, 19, 7, 0, secondsAfterDeadline, TimeSpan.Zero);

    var result = await scenario.CreateXpService().GetProgressAsync(7, now, TestContext.Current.CancellationToken);

    Assert.Equal((currentStreak, 2), (result.CurrentStreak, result.BestStreak));
  }

  [Theory]
  [InlineData("2026-10-05T07:00:00Z", "2026-10-05")]
  [InlineData("2026-10-05T07:00:01Z", "2026-10-12")]
  [InlineData("2026-11-02T08:00:00Z", "2026-11-02")]
  [InlineData("2026-11-02T08:00:01Z", "2026-11-09")]
  [InlineData("2026-12-19T18:00:00Z", "2027-01-04")]
  public async Task GetCurrentBonusQuizDueDate_AtWeeklyCutoff_UsesSchoolTimeAndSkipsHolidayMondays(string instant, string expected)
  {
    var scenario = await CurriculumScenario.CreateAsync(holidays: "Start,End\n2026-12-21,2026-12-28");
    var now = DateTimeOffset.Parse(instant, System.Globalization.CultureInfo.InvariantCulture);

    Assert.Equal(DateOnly.ParseExact(expected, "yyyy-MM-dd"), scenario.CreateXpService().GetCurrentBonusQuizDueDate(now));
  }

  [Fact]
  public async Task CreateWeeklyRows_EligibleSchoolWeek_CreatesOnlyAssignedCurrentStudentsAndPreservesExistingPoints()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync(students: """
      Id,Email,FirstName,LastName,TutorGroup,Classes
      7,a@example.test,Amy,Young,10A,10A/Sc1
      8,b@example.test,Bea,Abel,11A,11A/Sc1
      9,c@example.test,Cam,Jones,10B,10B/Ma1
      10,d@example.test,Dee,Hall,10A,10A/Sc1
      """);
    await scenario.AddCourseAsync(stage: 4);
    foreach (var year in new[] { 10, 11 })
      await scenario.Storage.AddAssignmentAsync("2027-04-12", $"{year}_science", 1);
    await scenario.AddLedgerRowAsync("2027-04-12", answers: 12);
    var xp = scenario.CreateXpService();

    await xp.CreateWeeklyRowsAsync(new DateOnly(2027, 4, 12), cancellationToken);
    await xp.CreateWeeklyRowsAsync(new DateOnly(2027, 4, 12), cancellationToken);

    var ledger = scenario.Storage.Tables.GetTableClient("xpledger");
    Assert.Equal(12, (await ledger.GetEntityAsync<XpLedgerEntity>("000007", "2027-04-12", cancellationToken: cancellationToken)).Value.AnswerPoints);
    Assert.Equal(0, (await ledger.GetEntityAsync<XpLedgerEntity>("000010", "2027-04-12", cancellationToken: cancellationToken)).Value.AnswerPoints);
    Assert.False((await ledger.GetEntityIfExistsAsync<XpLedgerEntity>("000008", "2027-04-12", cancellationToken: cancellationToken)).HasValue);
    Assert.False((await ledger.GetEntityIfExistsAsync<XpLedgerEntity>("000009", "2027-04-12", cancellationToken: cancellationToken)).HasValue);
  }

  [Fact]
  public async Task CreateWeeklyRows_IncompleteAssignment_DoesNotRequireCompletion()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync(students: "Id,Email,Classes\n7,a@example.test,7A/Sc1");
    await scenario.AddCourseAsync();
    await scenario.Storage.Tables.GetTableClient("assignments").AddEntityAsync(new AssignmentEntity
    {
      PartitionKey = "2026-11-02", RowKey = "07_science", Length = 2
    }, token);

    await scenario.CreateXpService().CreateWeeklyRowsAsync(new DateOnly(2026, 11, 2), token);

    Assert.Empty(await scenario.Storage.Tables.GetTableClient("xpledger").QueryAsync<XpLedgerEntity>(cancellationToken: token).ToListAsync(token));
  }

  [Fact]
  public async Task RecordAssignmentCompletion_CorruptLedger_LeavesExistingBalanceAndCompletedKeysUntouched()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.AddLedgerRowAsync("2026-11-02", answers: 12, completedKeys: "broken");
    var service = scenario.CreateXpService();

    var award = await service.RecordAssignmentCompletionAsync(new User { Id = 7 }, new DateOnly(2026, 11, 2), "07_science",
      DateTimeOffset.UnixEpoch, 4, token);

    Assert.Null(award);
    var row = await scenario.Storage.Tables.GetTableClient("xpledger")
      .GetEntityAsync<XpLedgerEntity>("000007", "2026-11-02", cancellationToken: token);
    Assert.Equal((12, "broken"), (row.Value.AnswerPoints, row.Value.CompletedKeysJson));
  }

  [Fact]
  public async Task RecordAssignmentCompletion_UnassignedCourse_NoPointsOrPhantomLedgerRow()
  {
    var scenario = await CurriculumScenario.CreateAsync();
    var service = scenario.CreateXpService();
    var token = TestContext.Current.CancellationToken;
    await scenario.AddCourseAsync();
    await scenario.Storage.AddAssignmentAsync("2026-11-02", "07_science", 4);

    var award = await service.RecordAssignmentCompletionAsync(new User { Id = 7, Classes = ["7A/Ma1"] },
      new DateOnly(2026, 11, 2), "07_science", DateTimeOffset.UnixEpoch, 4, token);

    Assert.Equal(0, award.NewlyAwardedXp);
    var ledger = scenario.Storage.Tables.GetTableClient("xpledger");
    Assert.False((await ledger.GetEntityIfExistsAsync<XpLedgerEntity>("000007", "2026-11-02", cancellationToken: token)).HasValue);
  }

  [Fact]
  public async Task GetLeaderboard_TiedAndInactiveStudents_AssignsCompetitionRanksToCurrentEarners()
  {
    var scenario = await CurriculumScenario.CreateAsync(students: """
      Id,Email,FirstName,LastName,TutorGroup,Classes
      7,alex@example.test,Alex,Young,7A,7A/Sc1
      8,pat@example.test,Pat,Baker,7B,7B/Sc1
      9,kim@example.test,Kim,Abel,7A,7A/Sc1
      10,lee@example.test,Lee,Innes,7B,7B/Sc1
      """);
    await scenario.AddLedgerRowAsync("2026-10-05", answers: 70, completion: 10);
    await scenario.AddLedgerRowAsync("2026-10-12", bonus: 20);
    await scenario.AddLedgerRowAsync("2026-10-05", answers: 100, studentKey: "000008");
    await scenario.AddLedgerRowAsync("2026-10-05", answers: 15, studentKey: "000009");
    await scenario.AddLedgerRowAsync("2026-10-05", answers: 200, studentKey: "000099");

    var entries = await scenario.CreateXpService().GetLeaderboardAsync(TestContext.Current.CancellationToken);

    Assert.Equal([
      new XpLeaderboardEntry(1, "Pat Baker", "7B", 100, "Apprentice", "Practitioner", 200),
      new XpLeaderboardEntry(1, "Alex Young", "7A", 100, "Apprentice", "Practitioner", 200),
      new XpLeaderboardEntry(3, "Kim Abel", "7A", 15, "Novice", "Apprentice", 85)
    ], entries);
  }

  [Theory]
  [InlineData(false, 0, 10)]
  [InlineData(true, 0, 20)]
  [InlineData(true, 1, 0)]
  public async Task RecordAssignmentCompletion_FinalSubmission_AwardsAnswerAndEligibleCompletionPointsOnce(bool previousWeekCompleted, int secondsLate, int completionPoints)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    var service = scenario.CreateXpService();
    var dueDate = new DateOnly(2026, 11, 2);
    var finished = new DateTimeOffset(2026, 11, 2, 8, 0, secondsLate, TimeSpan.Zero);
    var student = new User { Id = 7, Classes = ["7A/Sc1"] };
    await scenario.AddCourseAsync();
    await scenario.AddLedgerRowAsync("2026-10-26", completion: previousWeekCompleted ? 10 : 0);
    await scenario.Storage.AddAssignmentAsync("2026-11-02", "07_science", 4);
    await scenario.Storage.Tables.GetTableClient("submissions").AddEntityAsync(new AssignmentSubmissionEntity
    {
      PartitionKey = "2026-11-02", RowKey = "000007_07_science", CompletedAt = finished
    }, cancellationToken);

    var first = await service.RecordAssignmentCompletionAsync(student, dueDate, "07_science", finished, 4, cancellationToken);
    var replay = await service.RecordAssignmentCompletionAsync(student, dueDate, "07_science", finished, 4, cancellationToken);

    Assert.Equal(4 + completionPoints, first.NewlyAwardedXp);
    Assert.Equal(0, replay.NewlyAwardedXp);
    Assert.Equal((previousWeekCompleted ? 10 : 0) + 4 + completionPoints, replay.Progress.TotalXp);
  }
}
