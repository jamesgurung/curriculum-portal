using System.Net;
using CurriculumPortal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Integration.Assignments;

[Trait("Category", "Integration")]
[Trait("Feature", "Assignments")]
[Trait("Infrastructure", "InProcess")]
public class AssignmentAutomationTests
{
  [Theory]
  [InlineData(14, HttpStatusCode.Accepted)]
  [InlineData(14, HttpStatusCode.Forbidden)]
  [InlineData(15, HttpStatusCode.Accepted)]
  public async Task RunOnce_TokenExpiryWindow_RemindsOnlyFirstAdminAndContinuesAfterMailFailure(int days, HttpStatusCode status)
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CreateScenarioAsync(token);
    var expiry = scenario.Clock.GetUtcNow().AddDays(days);
    var account = scenario.Storage.Blobs.GetBlobContainerClient("config").GetBlobClient("serviceaccount.json");
    await account.UploadAsync(BinaryData.FromObjectAsJson(new { refreshTokenExpiresUtc = expiry }), true, token);
    using var graph = new MailGraph(status);

    var requests = await RunAsync(scenario, new NoOpBehaviourRecordService(), token, graph.Mail);

    Assert.Contains("POST /beta/education/classes/tutor/assignments/homework/publish", requests);
    if (days > 14)
    {
      Assert.Empty(graph.Messages);
      return;
    }
    var message = Assert.Single(graph.Messages);
    var recipient = Assert.Single(message.GetProperty("toRecipients").EnumerateArray());
    Assert.Equal("admin@example.test", recipient.GetProperty("emailAddress").GetProperty("address").GetString());
    var body = message.GetProperty("body").GetProperty("content").GetString();
    Assert.Contains("Monday 24 March 2025 at 08:05 UTC", body);
    Assert.Contains("https://school.example.test/serviceaccount", body);
  }

  [Fact]
  public async Task RunOnce_Holiday_SkipsReminderAndWeeklyWork()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await AssignmentScenario.CreateAsync(holidays: "Start,End\n2025-03-10,2025-03-10");
    var records = new FailingBehaviourService();

    var requests = await RunAsync(scenario, records, cancellationToken);

    // The first expiry check would initialise the account blob.
    var account = scenario.Storage.Blobs.GetBlobContainerClient("config").GetBlobClient("serviceaccount.json");
    Assert.False((await account.ExistsAsync(cancellationToken)).Value);
    Assert.Equal(0, records.Attempts);
    Assert.Empty(requests);
  }

  [Fact]
  public async Task RunOnce_AlreadyCancelled_StopsBeforeCheckingServiceAccount()
  {
    var scenario = await AssignmentScenario.CreateAsync();
    using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
    await cancellation.CancelAsync();

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => RunAsync(scenario, new NoOpBehaviourRecordService(), cancellation.Token));

    var account = scenario.Storage.Blobs.GetBlobContainerClient("config").GetBlobClient("serviceaccount.json");
    Assert.False((await account.ExistsAsync(TestContext.Current.CancellationToken)).Value);
  }

  [Fact]
  public async Task RunOnce_BehaviourFailure_StillSetsHomeworkForNextSchoolMonday()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CreateScenarioAsync(cancellationToken);
    var records = new FailingBehaviourService();

    var requests = await RunAsync(scenario, records, cancellationToken);

    Assert.Equal(1, records.Attempts);
    var assignments = await scenario.Storage.Tables.GetTableClient("assignments")
      .QueryAsync<AssignmentEntity>(cancellationToken: cancellationToken).ToListAsync(cancellationToken);
    var assignment = Assert.Single(assignments);
    Assert.Equal(("2025-03-31", "08_maths"), (assignment.PartitionKey, assignment.RowKey));
    Assert.Equal(["GET /beta/education/classes", "GET /beta/education/classes/tutor/assignments",
      "POST /beta/education/classes/tutor/assignments", "POST /beta/education/classes/tutor/assignments/homework/publish"], requests);
  }

  [Fact]
  public async Task RunOnce_MalformedQuestionBank_SkipsTeams()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CreateScenarioAsync(cancellationToken);
    var bank = scenario.Storage.Blobs.GetBlobContainerClient("curriculum").GetBlobClient("fractions.questions.json");
    await bank.UploadAsync(BinaryData.FromString("invalid"), true, cancellationToken);

    var requests = await RunAsync(scenario, new NoOpBehaviourRecordService(), cancellationToken);

    Assert.Empty(requests);
    Assert.Empty(await scenario.Storage.Tables.GetTableClient("assignments")
      .QueryAsync<AssignmentEntity>(cancellationToken: cancellationToken).ToListAsync(cancellationToken));
  }

  private static async Task<AssignmentScenario> CreateScenarioAsync(CancellationToken cancellationToken)
  {
    var scenario = await AssignmentScenario.CreateAsync(
      students: "Id,Email,FirstName,LastName,Classes,TutorGroup\n12,ada@example.test,Ada,West,\"8A/Tu,8X/Ma1\",8A",
      holidays: "Start,End\n2025-03-17,2025-03-24");
    scenario.Course.AssignmentLength = 1;
    await scenario.Courses.UpdateCourseAsync(scenario.Course, cancellationToken);
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = "maths", RowKey = "fractions", YearGroup = 8, Term = "Autumn", Title = "Fractions"
    }, cancellationToken);
    await scenario.Courses.UploadBlobAsync("fractions", new QuestionBank
    {
      Questions = [new() { Question = "Half of eight?", CorrectAnswer = "4" }]
    }, cancellationToken);
    return scenario;
  }

  private static async Task<List<string>> RunAsync(AssignmentScenario scenario, IBehaviourRecordService records, CancellationToken cancellationToken, MailService mail = null)
  {
    var requests = new List<string>();
    using var handler = new StubHttpHandler(request =>
    {
      var path = request.RequestUri.AbsolutePath;
      requests.Add($"{request.Method} {path}");
      if (path == "/beta/education/classes")
      {
        var classes = new[]
        {
          new { id = "tutor", externalName = "Test8A-Tu" }, new { id = "subject", externalName = "Test8X-Ma1" }
        };
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { value = classes }) };
      }
      if (request.Method == HttpMethod.Get)
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { value = Array.Empty<object>() }) };
      if (path.EndsWith("/publish", StringComparison.Ordinal))
        return new(HttpStatusCode.NoContent);
      return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { id = "homework" }) };
    });
    using var http = handler.CreateClient("graph");
    using var teams = TeamsGraph.Create(scenario.Courses, http);
    var options = TestOptions.Create();
    options.AdminEmails = " , admin@example.test , other@example.test";
    using var auth = new ServiceAccountAuthService(options, scenario.Storage.Blobs);
    using var automation = new AssignmentAutomationService(scenario.Service, teams, scenario.Config, options, auth, mail,
      records, null, scenario.Clock, NullLogger<AssignmentAutomationService>.Instance);
    await automation.RunOnceAsync(cancellationToken);
    return requests;
  }

  private sealed class FailingBehaviourService : IBehaviourRecordService
  {
    public int Attempts { get; private set; }

    public Task<(int Positive, int Negative)> IssueBehavioursAsync(Dictionary<string, List<User>> positiveStudentsByBehaviour,
      Dictionary<string, List<User>> negativeStudentsByBehaviour)
    {
      Attempts++;
      throw new InvalidOperationException("Behaviour provider unavailable");
    }
  }
}
