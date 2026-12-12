using Azure.Data.Tables;
using System.Net;
using CurriculumPortal.Tests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Integration.Assignments;

[Trait("Category", "Integration")]
[Trait("Feature", "Assignments")]
public sealed class AssignmentPageTests(AppFactory factory) : IClassFixture<AppFactory>
{
  [Fact]
  public async Task OpenLeaderboard_EarningStudent_ShowsRankAndProgressWithoutExposingEmail()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = new CurriculumScenario(factory.Storage, factory.Services.GetRequiredService<ConfigService>());
    await scenario.AddLedgerRowAsync("2026-09-07", answers: 100, studentKey: "000003");
    using var teacher = factory.NewClient(Roles.Teacher);

    var page = await teacher.GetStringAsync("/leaderboard", token);

    Assert.Contains("Sam Student", page);
    Assert.Contains("Apprentice", page);
    Assert.Contains("Practitioner", page);
    Assert.DoesNotContain("student@example.test", page);
  }

  private async Task PrepareSubmissionAsync(HttpClient client, string date)
  {
    var token = TestContext.Current.CancellationToken;
    var path = $"/assignments/algebra/year-7/{date}";
    await factory.Storage.Tables.GetTableClient("assignments").UpsertEntityAsync(new AssignmentEntity
    {
      PartitionKey = date, RowKey = "07_algebra", Length = 1
    }, TableUpdateMode.Replace, token);
    await factory.Storage.Tables.GetTableClient("questions").UpsertEntityAsync(new AssignmentQuestionEntity
    {
      PartitionKey = date, RowKey = "07_algebra_000", Question = "Solve x + 1 = 3",
      CorrectAnswer = "2", IncorrectAnswer1 = "1", IncorrectAnswer2 = "3", IncorrectAnswer3 = "4"
    }, TableUpdateMode.Replace, token);
    await factory.Storage.Tables.GetTableClient("submissions").UpsertEntityAsync(new AssignmentSubmissionEntity
    {
      PartitionKey = date, RowKey = "000003_07_algebra", ClassName = "7A/Ma",
      Progress = "1,1230,0,0", LockedUntil = DateTimeOffset.UnixEpoch
    }, TableUpdateMode.Replace, token);
    var page = await client.GetStringAsync(path, token);
    Assert.Contains("Solve x", page);
    Assert.Contains($"{path}/submit", page);
    var csrf = AppFactory.AntiforgeryTokenRegex.Match(page);
    Assert.True(csrf.Success);
    client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", csrf.Groups[1].Value);
  }

  [Theory]
  [InlineData(0, HttpStatusCode.BadRequest)]
  [InlineData(1, HttpStatusCode.Conflict)]
  public async Task SubmitBonusAnswer_InvalidOrExpiredAttempt_RejectsRequest(int questionNumber, HttpStatusCode expected)
  {
    using var client = factory.NewClient(Roles.Student);
    await PrepareSubmissionAsync(client, DateTime.UtcNow.ToString("yyyy-MM-dd"));

    using var response = await client.PostAsJsonAsync("/bonus-quiz/submit",
      new { attemptId = "old", questionNumber, answer = 0 }, TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
  }

  [Theory]
  [InlineData("algebra", 7, "bad-date", 1, HttpStatusCode.BadRequest)]
  [InlineData("unknown", 7, null, 1, HttpStatusCode.NotFound)]
  [InlineData("algebra", 8, null, 1, HttpStatusCode.Forbidden)]
  [InlineData("algebra", 7, null, 0, HttpStatusCode.BadRequest)]
  [InlineData("algebra", 7, null, 2, HttpStatusCode.Conflict)]
  public async Task SubmitAnswer_InvalidRequest_RejectsAndPreservesSubmission(string course, int year, string dueDate,
    int questionNumber, HttpStatusCode expected)
  {
    var token = TestContext.Current.CancellationToken;
    var date = DateTime.UtcNow.ToString("yyyy-MM-dd");
    using var client = factory.NewClient(Roles.Student);
    await PrepareSubmissionAsync(client, date);

    using var response = await client.PostAsJsonAsync($"/assignments/{course}/year-{year}/{dueDate ?? date}/submit",
      new { questionNumber, answer = 3 }, token);

    Assert.Equal(expected, response.StatusCode);
    var submission = await factory.Storage.Tables.GetTableClient("submissions")
      .GetEntityAsync<AssignmentSubmissionEntity>(date, "000003_07_algebra", cancellationToken: token);
    Assert.Equal("1,1230,0,0", submission.Value.Progress);
    Assert.Null(submission.Value.CompletedAt);
  }

  [Fact]
  public async Task SubmitAnswer_StudentEnrolledInCourse_PersistsCompletion()
  {
    var token = TestContext.Current.CancellationToken;
    var date = DateTime.UtcNow.ToString("yyyy-MM-dd");
    var path = $"/assignments/algebra/year-7/{date}";
    using var client = factory.NewClient(Roles.Student);
    await PrepareSubmissionAsync(client, date);

    using var response = await client.PostAsJsonAsync($"{path}/submit", new { questionNumber = 1, answer = 3 }, token);
    response.EnsureSuccessStatusCode();
    var result = await response.Content.ReadFromJsonAsync<AssignmentAnswerResponse>(token);
    Assert.Equal(1, result.CompletedQuestions);
    Assert.Null(result.NextQuestion);
    var submission = await factory.Storage.Tables.GetTableClient("submissions")
      .GetEntityAsync<AssignmentSubmissionEntity>(date, "000003_07_algebra", cancellationToken: token);
    Assert.NotNull(submission.Value.CompletedAt);
  }

  [Theory]
  [InlineData(Roles.Student, "false")]
  [InlineData(Roles.Teacher, "true")]
  public async Task OpenAssignments_SignedInUser_ExposesOnlyTheirDashboard(string role, string staff)
  {
    using var client = factory.NewClient(role);
    var page = await client.GetStringAsync("/assignments", TestContext.Current.CancellationToken);
    Assert.Contains($"\"isStaff\":{staff}", page);
  }

  [Theory]
  [InlineData("algebra", 7, "invalid")]
  [InlineData("unknown", 7, null)]
  [InlineData("algebra", 8, null)]
  public async Task OpenDetail_InvalidOrUnavailableAssignment_ReturnsNotFound(string course, int year, string dueDate)
  {
    using var student = factory.NewClient(Roles.Student);
    var date = dueDate ?? DateTime.UtcNow.ToString("yyyy-MM-dd");

    using var response = await student.GetAsync($"/assignments/{course}/year-{year}/{date}", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }

  [Fact]
  public async Task SendTestCompletionEmails_MultipleRecipients_RendersOneOfEachForFirstAdminOnly()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await AssignmentScenario.CreateAsync(
      teachers: """
        Id,Email,FirstName,LastName,Classes
        10,tutor@example.test,Tess,Tutor,"8A/Tu,8X/Ma1"
        11,other@example.test,Oli,Other,"8B/Tu,8X/Ma1"
        """,
      students: """
        Id,Email,FirstName,LastName,Classes,TutorGroup
        12,ada@example.test,Ada,West,8X/Ma1,8A
        13,ben@example.test,Ben,East,8X/Ma1,8B
        """);
    await scenario.Courses.UpdateCourseAsync(scenario.Course, token);
    await scenario.AddAssignmentAsync();
    await scenario.AddSubmissionAsync("1,0123,1,1;2,0123,1,1", completed: 2);
    using var graph = new MailGraph();
    var messages = graph.Messages;
    var options = new AppOptions { AdminEmails = " , first@example.test , second@example.test" };
    using var automation = new AssignmentAutomationService(scenario.Service, null, scenario.Config, options, null, graph.Mail,
      null, factory.Services.GetRequiredService<IServiceScopeFactory>(), scenario.Clock, NullLogger<AssignmentAutomationService>.Instance);

    var counts = await automation.SendTestCompletionEmailsAsync(token);

    Assert.Equal((1, 1), counts);
    Assert.Equal(2, messages.Count);
    Assert.All(messages, message =>
    {
      var recipient = Assert.Single(message.GetProperty("toRecipients").EnumerateArray());
      Assert.Equal("first@example.test", recipient.GetProperty("emailAddress").GetProperty("address").GetString());
      Assert.Contains("https://school.example.test/assignments", message.GetProperty("body").GetProperty("content").GetString());
    });
    var tutor = Assert.Single(messages, m => m.GetProperty("subject").GetString() == "8B Completed 0% of Quizzes");
    var tutorHtml = tutor.GetProperty("body").GetProperty("content").GetString();
    Assert.Contains("Year 8 Leaderboard", tutorHtml);
    Assert.Contains("Ben East", tutorHtml);
    Assert.DoesNotContain("Ada West", tutorHtml);
    var teacher = Assert.Single(messages, m => m.GetProperty("subject").GetString() == "Your Classes Completed 50% of Quizzes");
    var teacherHtml = teacher.GetProperty("body").GetProperty("content").GetString();
    Assert.Contains("8X/Ma1", teacherHtml);
    Assert.Contains("Ada West", teacherHtml);
    Assert.Contains("Ben East", teacherHtml);
  }
}
