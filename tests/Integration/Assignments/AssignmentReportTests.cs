using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Assignments;

[Trait("Category", "Integration")]
[Trait("Feature", "Assignments")]
[Trait("Infrastructure", "InProcess")]
public class AssignmentReportTests
{
  [Fact]
  public async Task GetWeeklyCompletionReports_MixedRoster_ReportsOnlyAssignedClassesAndRanksTutorGroups()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await AssignmentScenario.CreateAsync(
      teachers: """
        Id,Email,FirstName,LastName,Classes
        10,tutor@example.test,Tess,Tutor,"8A/Tu,8X/Ma1"
        11,other@example.test,Oli,Other,8X/Fr1
        """,
      students: """
        Id,Email,FirstName,LastName,Classes,TutorGroup
        12,ada@example.test,Ada,West,8X/Ma1,8A
        13,ben@example.test,Ben,East,8X/Ma1,8B
        14,cy@example.test,Cy,North,8X/Fr1,8A
        """);
    await scenario.Courses.UpdateCourseAsync(scenario.Course, cancellationToken);
    var due = AssignmentScenario.DueDate;
    var dateKey = due.ToString("yyyy-MM-dd");
    await scenario.AddAssignmentAsync();
    await scenario.Storage.Tables.GetTableClient("submissions").AddEntityAsync(new AssignmentSubmissionEntity
    {
      PartitionKey = dateKey, RowKey = "000012_08_maths", Completed = 2, LockedUntil = DateTimeOffset.UnixEpoch
    }, cancellationToken);

    var report = await scenario.Service.GetWeeklyCompletionReportsAsync(due);

    Assert.Equal(due, report.DueDate);
    var teacher = Assert.Single(report.Teachers);
    Assert.Equal("tutor@example.test", teacher.Teacher.Email);
    var subject = Assert.Single(teacher.Classes);
    Assert.Equal(("8X/Ma1", "Mathematics", 2, 4, 50),
      (subject.ClassName, subject.CourseName, subject.CompletedQuestions, subject.TotalQuestions, subject.CompletionPercentage));
    Assert.Equal([("Ada West", 100), ("Ben East", 0)], subject.Students.Select(s => (s.Name, s.CompletionPercentage)));
    var tutor = Assert.Single(report.Tutors);
    Assert.Equal("8A", tutor.TutorGroup);
    Assert.Equal(100, tutor.CompletionPercentage);
    Assert.Equal([(1, "8A", true), (2, "8B", false)], tutor.TutorGroups.Select(g => (g.Rank, g.TutorGroup, g.IsCurrentTutorGroup)));

    var completions = await scenario.Service.GetStudentsWithCompletionAsync(due);
    Assert.Equal([(12, "KS3", 100d), (13, "KS3", 0d)],
      completions.OrderBy(c => c.Student.Id).Select(c => (c.Student.Id, c.BehaviourCode, c.CompletionRate)));
  }

  [Fact]
  public async Task GetStudentAssignments_UnmatchedClasses_ReturnsEmptyListsAndInitialRank()
  {
    var scenario = await AssignmentScenario.CreateAsync();
    scenario.Student.Classes = ["8A/Tu", "unknown"];

    var student = await scenario.Service.GetStudentAssignmentsAsync(scenario.Student);

    Assert.Empty(student.ToDo);
    Assert.Empty(student.Past);
    Assert.Equal(0, student.Gamification.TotalXp);
    Assert.Equal("Novice", student.Gamification.CurrentRank);
    Assert.Null(student.BonusQuiz);
  }

  [Fact]
  public async Task GetStaffAssignments_UpcomingPartiallyCompletedQuiz_ShowsClassTotalsAndStudentCard()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await AssignmentScenario.CreateAsync(
      teachers: "Id,Email,FirstName,LastName,Classes\n10,tutor@example.test,Tess,Tutor,8X/Ma1",
      students: "Id,Email,FirstName,LastName,Classes,TutorGroup,PupilPremium\n12,ada@example.test,Ada,West,8X/Ma1,8A,true");
    await scenario.Courses.UpdateCourseAsync(scenario.Course, cancellationToken);
    var teacher = Assert.Single(scenario.Config.Teachers);
    // The next Monday falls in the new academic year, when year 8 becomes year 9.
    scenario.Clock.SetUtcNow(new DateTimeOffset(2025, 7, 31, 12, 0, 0, TimeSpan.Zero));
    const string upcoming = "2025-08-04";
    await scenario.Storage.AddAssignmentAsync(upcoming, "09_maths", 2);
    await scenario.Storage.Tables.GetTableClient("submissions").AddEntityAsync(new AssignmentSubmissionEntity
    {
      PartitionKey = upcoming, RowKey = "000012_09_maths", Completed = 1,
      Progress = "2,1230,1,0;1,0123,1,1", LockedUntil = DateTimeOffset.UnixEpoch
    }, cancellationToken);

    var staff = await scenario.Service.GetStaffAssignmentsAsync(teacher);
    var cell = Assert.Single(Assert.Single(staff.Classes).Cells, c => c.DueDate == upcoming);
    Assert.True(cell.HasAssignment);
    Assert.Equal((1, 2, 2, 1), (cell.Completed, cell.Total, cell.Attempted, cell.FirstTimeCorrect));
    Assert.Equal((1, 2), (cell.PupilPremiumCompleted, cell.PupilPremiumTotal));
    var student = await scenario.Service.GetStudentAssignmentsAsync(scenario.Student);
    var card = Assert.Single(student.ToDo);
    Assert.Equal((upcoming, "Mathematics", 1, 2), (card.DueDate, card.CourseName, card.Completed, card.TotalQuestions));
    Assert.Equal(9, card.YearGroup);
    Assert.Equal($"/assignments/maths/year-{card.YearGroup}/{upcoming}", card.Href);
    Assert.Empty(student.Past);
  }

  [Fact]
  public async Task GetStaffAssignments_MixedAttempts_SeparatesClassAndCourseQuestionStatistics()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await AssignmentScenario.CreateAsync(
      teachers: "Id,Email,FirstName,LastName,Classes\n10,tutor@example.test,Tess,Tutor,8X/Ma1",
      students: """
        Id,Email,FirstName,LastName,Classes,TutorGroup,PupilPremium
        12,ada@example.test,Ada,West,8X/Ma1,8A,true
        13,ben@example.test,Ben,East,8X/Ma2,8A,false
        14,cy@example.test,Cy,North,8X/Ma2,8B,false
        """);
    await scenario.Courses.UpdateCourseAsync(scenario.Course, token);
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = "maths", RowKey = "algebra", Title = "Algebra", YearGroup = 8
    }, token);
    await scenario.AddAssignmentAsync();
    await scenario.AddSubmissionAsync("2,0123,0,0;1,0123,1,1", completed: 1);
    await scenario.Storage.Tables.GetTableClient("submissions").AddEntityAsync(new AssignmentSubmissionEntity
    {
      PartitionKey = AssignmentScenario.DueDateKey, RowKey = "000013_08_maths", Completed = 1,
      Progress = "2,0123,1,0;1,0123,2,1", LockedUntil = DateTimeOffset.UnixEpoch
    }, token);
    scenario.Clock.Advance(TimeSpan.FromDays(1));
    var teacher = Assert.Single(scenario.Config.Teachers);

    var staff = await scenario.Service.GetStaffAssignmentsAsync(teacher);

    var ownClass = Assert.Single(staff.Classes);
    var classDetail = Assert.Single(staff.Details, row => row.Id == ownClass.DetailId);
    Assert.Equal([(1, 100), (0, 0)], classDetail.Questions.Select(q => (q.Attempted, q.Percentage)));
    var course = Assert.Single(staff.Courses);
    var cell = Assert.Single(course.Cells, c => c.HasAssignment);
    Assert.Equal((2, 6, 3, 1), (cell.Completed, cell.Total, cell.Attempted, cell.FirstTimeCorrect));
    Assert.Equal((1, 2, 1, 1), (cell.PupilPremiumCompleted, cell.PupilPremiumTotal, cell.PupilPremiumAttempted, cell.PupilPremiumFirstTimeCorrect));
    var courseDetail = Assert.Single(staff.Details, row => row.Id == course.DetailId);
    Assert.Equal(["8X/Ma1", "8X/Ma2"], courseDetail.Rows.Select(row => row.Title));
    Assert.Equal(ownClass.DetailId, courseDetail.Rows[0].DetailId);
    Assert.Equal([("Question 1", 2, 1, 50), ("Question 2", 1, 0, 0)],
      courseDetail.Questions.Select(q => (q.QuestionText, q.Attempted, q.FirstTimeCorrect, q.Percentage)));

    var student = await scenario.Service.GetStudentAssignmentsAsync(scenario.Student);
    Assert.Empty(student.ToDo);
    Assert.False(Assert.Single(student.Past).IsComplete);
  }

  [Fact]
  public async Task GetStaffAssignments_CachedCompletion_RefreshesAfterSevenDaysOnInjectedClock()
  {
    var scenario = await AssignmentScenario.CreateAsync(
      teachers: "Id,Email,FirstName,LastName,Classes\n10,tutor@example.test,Tess,Tutor,8X/Ma1",
      students: "Id,Email,FirstName,LastName,Classes,TutorGroup\n12,ada@example.test,Ada,West,8X/Ma1,8A");
    await scenario.Courses.UpdateCourseAsync(scenario.Course, TestContext.Current.CancellationToken);
    await scenario.AddAssignmentAsync();
    var teacher = Assert.Single(scenario.Config.Teachers);
    async Task<int> GetCompletedAsync()
    {
      var staff = await scenario.Service.GetStaffAssignmentsAsync(teacher);
      return Assert.Single(Assert.Single(staff.Classes).Cells, cell => cell.DueDate == AssignmentScenario.DueDateKey).Completed;
    }

    Assert.Equal(0, await GetCompletedAsync());
    await scenario.AddSubmissionAsync("1,0123,1,1;2,0123,0,0", completed: 1);
    scenario.Clock.Advance(TimeSpan.FromDays(7) - TimeSpan.FromSeconds(1));
    Assert.Equal(0, await GetCompletedAsync());
    scenario.Clock.Advance(TimeSpan.FromSeconds(1));
    Assert.Equal(1, await GetCompletedAsync());
  }

  [Fact]
  public async Task SendTestCompletionEmails_NoAssignments_ReturnsZeroRecipients()
  {
    var scenario = await AssignmentScenario.CreateAsync();
    using var automation = new AssignmentAutomationService(scenario.Service, null, scenario.Config,
      new AppOptions { AdminEmails = "admin@example.test" }, null, null, null, null, scenario.Clock, null);

    var counts = await automation.SendTestCompletionEmailsAsync(TestContext.Current.CancellationToken);

    Assert.Equal((0, 0), counts);
  }
}
