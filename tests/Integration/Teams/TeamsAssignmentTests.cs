using System.Net;
using System.Text.Json;
using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Kiota.Abstractions;

namespace CurriculumPortal.Tests.Integration.Teams;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "Teams")]
public class TeamsAssignmentTests
{
  private readonly TestStorage _storage = new();

  [Theory]
  [InlineData("2025-01-15", "10A/Mu1", "Homework: Music & Sound knowledge quiz", 8)]
  [InlineData("2025-07-15", "12A/Mu1", "Homework: Music Technology knowledge quiz", 7)]
  [InlineData("2025-07-15", "8A/Mu1", "Homework: Complete knowledge quizzes", 7)]
  public async Task SetAssignments_MatchingClass_PublishesRelevantHomeworkAtEightUkTime(string date, string className, string title, int utcHour)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var courses = new CourseService(_storage.Blobs, _storage.Tables, await _storage.LoadConfigAsync());
    await courses.UpdateCourseAsync(new() { PartitionKey = "course", RowKey = "music4", Name = "Music & Sound", SubjectCode = "Mu", KeyStage = 4, Leaders = "" }, cancellationToken);
    await courses.UpdateCourseAsync(new() { PartitionKey = "course", RowKey = "music5", Name = "Music Technology", SubjectCode = "Mu", KeyStage = 5, Leaders = "" }, cancellationToken);
    var paths = new List<string>();
    JsonElement assignment = default;
    using var handler = new StubHttpHandler(request =>
    {
      var path = request.RequestUri.AbsolutePath;
      paths.Add($"{request.Method} {path}");
      if (path == "/beta/education/classes")
      {
        Assert.Equal("startswith(externalName,'Test')", QueryHelpers.ParseQuery(request.RequestUri.Query)["$filter"].ToString());
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { value = new[] { new { id = "class-a", externalName = "Test" + className.Replace('/', '-') } } }) };
      }
      if (request.Method == HttpMethod.Get)
      {
        Assert.Equal($"dueDateTime ge {date}T00:00:00Z and dueDateTime le {date}T23:59:59Z", QueryHelpers.ParseQuery(request.RequestUri.Query)["$filter"].ToString());
        return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { value = Array.Empty<object>() }) };
      }
      if (path.EndsWith("/publish", StringComparison.Ordinal))
        return new(HttpStatusCode.NoContent);
      using var stream = request.Content.ReadAsStream();
      assignment = JsonSerializer.Deserialize<JsonElement>(stream);
      return new(HttpStatusCode.Created) { Content = JsonContent.Create(new { id = "homework" }) };
    });
    using var http = handler.CreateClient("graph");
    using var service = TeamsGraph.Create(courses, http);
    var due = DateOnly.ParseExact(date, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    await service.SetAssignmentsAsync(due, [className.ToLowerInvariant()]);

    Assert.Equal(["GET /beta/education/classes", "GET /beta/education/classes/class-a/assignments",
      "POST /beta/education/classes/class-a/assignments", "POST /beta/education/classes/class-a/assignments/homework/publish"], paths);
    Assert.Equal(title, assignment.GetProperty("displayName").GetString());
    Assert.Equal(due.ToDateTime(new TimeOnly(utcHour, 0)), assignment.GetProperty("dueDateTime").GetDateTimeOffset().UtcDateTime);
    var body = assignment.GetProperty("instructions").GetProperty("content").GetString();
    Assert.Contains("https://school.example.test/assignments", body);
    if (title.Contains('&'))
      Assert.Contains("Music &amp; Sound", body);
  }

  [Theory]
  [InlineData("7A/Hi1", 2)]
  [InlineData("7B/Hi1", 1)]
  public async Task SetAssignments_ExistingOrUnrequestedClass_AvoidsSendingNewHomework(string requested, int expectedReads)
  {
    var courses = new CourseService(_storage.Blobs, _storage.Tables, await _storage.LoadConfigAsync());
    var reads = 0;
    using var handler = new StubHttpHandler(request =>
    {
      Assert.Equal(HttpMethod.Get, request.Method);
      reads++;
      var content = (reads, request.RequestUri.AbsolutePath) switch
      {
        (1, "/beta/education/classes") =>
          JsonContent.Create(new { value = new[] { new { id = "class-a", externalName = "Test7A-Hi1" } } }),
        (2, "/beta/education/classes/class-a/assignments") =>
          JsonContent.Create(new { value = new[] { new { id = "existing", displayName = "Homework: Complete knowledge quizzes" } } }),
        _ => throw new InvalidOperationException($"Unexpected Graph read {request.RequestUri}")
      };
      return new(HttpStatusCode.OK) { Content = content };
    });
    using var http = handler.CreateClient("graph");
    using var service = TeamsGraph.Create(courses, http);

    await service.SetAssignmentsAsync(new DateOnly(2025, 10, 2), [requested]);

    Assert.Equal(expectedReads, reads);
  }

  [Fact]
  public async Task SetAssignments_MatchingClassOnNextPage_FollowsContinuationAndUsesClassSubject()
  {
    var courses = new CourseService(_storage.Blobs, _storage.Tables, await _storage.LoadConfigAsync());
    var reads = 0;
    using var handler = new StubHttpHandler(request =>
    {
      Assert.Equal(HttpMethod.Get, request.Method);
      Assert.Equal("graph.example.test", request.RequestUri.Host);
      var page = (++reads, request.RequestUri.AbsolutePath) switch
      {
        (1, "/beta/education/classes") => """
          {"value":[{"id":"unrelated","externalName":"Test7A-Hi1"}],
           "@odata.nextLink":"https://graph.example.test/beta/education/classes?$skiptoken=second"}
          """,
        (2, "/beta/education/classes") when request.RequestUri.Query == "?$skiptoken=second" => """
          {"value":[{"id":"target","externalName":"Test10A-Mu1"}]}
          """,
        (3, "/beta/education/classes/target/assignments") => """
          {"value":[{"id":"existing","displayName":"Homework: Mu knowledge quiz"}]}
          """,
        _ => throw new InvalidOperationException($"Unexpected Graph read {request.RequestUri}")
      };
      return new(HttpStatusCode.OK) { Content = new StringContent(page, System.Text.Encoding.UTF8, "application/json") };
    });
    using var http = handler.CreateClient("graph");
    using var service = TeamsGraph.Create(courses, http);

    await service.SetAssignmentsAsync(new DateOnly(2025, 10, 2), ["10A/Mu1"]);

    Assert.Equal(3, reads);
  }

  [Fact]
  public async Task SetAssignments_GraphDeniesRead_SurfacesProviderFailure()
  {
    var courses = new CourseService(_storage.Blobs, _storage.Tables, await _storage.LoadConfigAsync());
    var reads = 0;
    using var handler = new StubHttpHandler(request =>
    {
      Assert.Equal(HttpMethod.Get, request.Method);
      Assert.Equal("/beta/education/classes", request.RequestUri.AbsolutePath);
      Assert.Equal(1, ++reads);
      return new(HttpStatusCode.Forbidden)
      {
        Content = JsonContent.Create(new { error = new { code = "AccessDenied", message = "No permission to read classes" } })
      };
    });
    using var http = handler.CreateClient("graph");
    using var service = TeamsGraph.Create(courses, http);

    var error = await Assert.ThrowsAnyAsync<ApiException>(() => service.SetAssignmentsAsync(new DateOnly(2025, 10, 2), ["7A/Hi1"]));

    Assert.Equal(1, reads);
    Assert.Equal(403, error.ResponseStatusCode);
  }
}
