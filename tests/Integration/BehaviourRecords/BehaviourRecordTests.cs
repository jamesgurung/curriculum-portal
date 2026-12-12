using System.Collections.Specialized;
using System.Net;
using System.Text.Json;
using System.Web;
using BromcomEssentials;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.BehaviourRecords;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "BehaviourRecords")]
public class BehaviourRecordTests
{
  private readonly TestStorage _storage = new();
  private static readonly User Student = new() { Id = 42, TutorGroup = "10F" };

  [Fact]
  public async Task IssueBehaviours_BromcomGroupsWithDuplicateStudents_PostsOneEventPerStudentAndGroup()
  {
    var config = await _storage.LoadConfigAsync();
    await config.UpdateDataFileAsync("bromcom-behaviours.json", """{"staffId":7,"positive":{"eventTypeId":11,"points":2},"negative":{"eventTypeId":12,"points":-1}}""");
    var courses = new CourseService(_storage.Blobs, _storage.Tables, config);
    await courses.UpdateCourseAsync(new() { PartitionKey = "course", RowKey = "history", Name = "History", KeyStage = 4, SubjectCode = "Hi", Leaders = "" }, TestContext.Current.CancellationToken);
    var events = new List<JsonElement>();
    using var handler = new StubHttpHandler(request =>
    {
      Assert.Equal(HttpMethod.Post, request.Method);
      Assert.Equal("/v2/BehaviourEventRecords", request.RequestUri.AbsolutePath);
      using var stream = request.Content.ReadAsStream();
      events.Add(JsonSerializer.Deserialize<JsonElement>(stream));
      return new(HttpStatusCode.OK) { Content = new StringContent("""{"success":true}""") };
    });
    using var http = handler.CreateClient("bromcom");
    var service = new BromcomService(config, courses, new SchoolBromcomClient("test", "sample", 99, http));

    var counts = await service.IssueBehavioursAsync(new() { ["hi"] = [Student, Student] }, new() { ["KS3"] = [new() { Id = 43 }] });

    Assert.Equal((1, 1), counts);
    Assert.Equal([42, 43], events.Select(e => e.GetProperty("studentId").GetInt32()));
    Assert.Equal([11, 12], events.Select(e => e.GetProperty("eventId").GetInt32()));
    Assert.Equal([2, -1], events.Select(e => e.GetProperty("adjustment").GetInt32()));
    Assert.Equal(["History knowledge quiz complete", "Knowledge quizzes incomplete"], events.Select(e => e.GetProperty("comment").GetString()));
    Assert.All(events, e => Assert.Equal(7, e.GetProperty("ownerId").GetInt32()));
  }

  [Theory]
  [InlineData(null, "not configured")]
  [InlineData("{}", "invalid")]
  [InlineData("not json", "invalid")]
  [InlineData("""{"staffId":7,"positive":{"eventTypeId":1}}""", "invalid")]
  public async Task IssueBehaviours_MissingOrInvalidBromcomSettings_ExplainsConfigurationFailure(string settings, string reason)
  {
    var config = await _storage.LoadConfigAsync();
    if (settings is not null)
      await config.UpdateDataFileAsync("bromcom-behaviours.json", settings);
    using var handler = new StubHttpHandler(_ => throw new InvalidOperationException("Unexpected Bromcom request."));
    using var http = handler.CreateClient("bromcom");
    var service = new BromcomService(config, new(_storage.Blobs, _storage.Tables, config), new("test", "sample", 99, http));

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.IssueBehavioursAsync(new() { ["KS3"] = [Student] }, []));

    Assert.Contains($"Bromcom behaviour settings are {reason}", error.Message);
  }

  [Theory]
  [InlineData(null, "password")]
  [InlineData("teacher@example.test", " ")]
  public async Task IssueBehaviours_IncompleteClassChartsCredentials_ReportsConfigurationError(string email, string password)
  {
    var service = new ClassChartsService(new() { ClassChartsEmail = email, ClassChartsPassword = password }, await _storage.LoadConfigAsync());

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.IssueBehavioursAsync([], new() { ["KS3"] = [Student] }));

    Assert.Contains("email and password must be configured", error.Message);
  }

  private const string Settings = """
    {"KS3":{"positive":{"id":1,"reason":"Complete & checked","score":1,"icon":"up"},"negative":{"id":2,"reason":"Incomplete","score":-1,"icon":"down"}}}
    """;
  private const string Session = """
    {"csrf_session": "0123456789abcdef0123456789abcdef","csrf_school_id": 91, "ready":true}
    """;

  private async Task<ClassChartsService> ClassChartsAsync(Func<HttpRequestMessage, HttpResponseMessage> respond, string settings = Settings)
  {
    var config = await _storage.LoadConfigAsync();
    if (settings != null) await config.UpdateDataFileAsync("classcharts-behaviours.json", settings);
    return new ClassChartsService(new() { ClassChartsEmail = "teacher@example.test", ClassChartsPassword = "fixture" }, config)
    {
      CreateHandler = () => new StubHttpHandler(respond)
    };
  }

  [Theory]
  [InlineData(null, "not configured")]
  [InlineData("broken", "invalid")]
  [InlineData("{}", "invalid")]
  [InlineData("""{"KS3":{"positive":{"id":1,"reason":"done","icon":"up"}}}""", "invalid")]
  public async Task IssueBehaviours_InvalidClassChartsSettings_FailsBeforeLogin(string settings, string reason)
  {
    var service = await ClassChartsAsync(_ => throw new Xunit.Sdk.XunitException("Unexpected login"), settings);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.IssueBehavioursAsync([], new() { ["KS3"] = [Student] }));

    Assert.Contains($"Class Charts behaviour settings are {reason}", error.Message);
  }

  [Fact]
  public async Task IssueBehaviours_PagedClassChartsRoster_ExcludesAmbiguousNamesAndMatchesWithinYear()
  {
    var sam = new User { Id = 1, FirstName = "Sam", LastName = "O'Neil", TutorGroup = "8A" };
    var olderSam = new User { Id = 2, FirstName = "Sam", LastName = "O'Neil", TutorGroup = "9B" };
    var duplicate = new User { Id = 3, FirstName = "Lee", LastName = "Chan", TutorGroup = "8B" };
    var posts = new List<NameValueCollection>();
    var service = await ClassChartsAsync(request =>
    {
      using var reader = request.Content == null ? null : new StreamReader(request.Content.ReadAsStream());
      var form = HttpUtility.ParseQueryString(reader?.ReadToEnd() ?? "");
      switch (request.Method.Method, request.RequestUri.AbsolutePath)
      {
        case ("GET", "/account/login"): return new(HttpStatusCode.OK);
        case ("POST", "/account/login"):
          Assert.Equal("teacher@example.test", form["email"]);
          return new(HttpStatusCode.Found);
        case ("GET", "/lesson"): return new(HttpStatusCode.OK) { Content = new StringContent(Session) };
        case ("POST", "/nolesson/loadpupils"):
          var page = (form["year"], form["offset"]) switch
          {
            ("8", "0") => """{"lesson_pupil_id":41,"pupil_firstname":"Lee","pupil_lastname":"Chan"}""",
            ("8", "100") => """
              [{"lesson_pupil_id":42,"pupil_firstname":"LEE","pupil_lastname":"Chan"},
               {"lesson_pupil_id":43,"pupil_firstname":"Sam","pupil_lastname":"O&#39;Neil"}]
              """,
            ("9", "0") => """{"lesson_pupil_id":51,"pupil_firstname":"Sam","pupil_lastname":"O&#39;Neil"}""",
            ("8", "200") or ("9", "100") => "[]",
            _ => throw new InvalidOperationException("Unexpected roster page")
          };
          return new(HttpStatusCode.OK) { Content = new StringContent(page) };
        case ("POST", "/apilesson/addbehaviour"):
          posts.Add(form);
          return new(HttpStatusCode.OK);
        default: throw new InvalidOperationException($"Unexpected request to {request.RequestUri}");
      }
    });

    var counts = await service.IssueBehavioursAsync(new() { ["ks3"] = [sam, duplicate, sam] }, new() { ["KS3"] = [olderSam] });

    Assert.Equal((1, 1), counts);
    Assert.Equal(["43", "51"], posts.Select(p => p["lesson_pupil_id[]"]));
    Assert.Equal(["1", "2"], posts.Select(p => p["behaviour_id"]));
    Assert.Equal(["1", "-1"], posts.Select(p => p["score"]));
    Assert.Equal("Complete & checked", posts[0]["reason"]);
    Assert.All(posts, post =>
    {
      Assert.Equal("91", post["csrf_school_id"]);
      Assert.Equal("0123456789abcdef0123456789abcdef", post["csrf"]);
    });
  }

  [Theory]
  [InlineData(HttpStatusCode.Unauthorized, "", "login failed")]
  [InlineData(HttpStatusCode.Found, "login page", "missing Class Charts CSRF token")]
  [InlineData(HttpStatusCode.Found, """{"csrf_session": "0123456789abcdef0123456789abcdef"}""", "missing school ID")]
  [InlineData(HttpStatusCode.Found, """{"csrf_session": "0123456789abcdef0123456789abcdef","csrf_school_id": null,}""", "invalid school ID")]
  public async Task IssueBehaviours_RejectedOrIncompleteSession_StopsBeforeRoster(HttpStatusCode status, string lesson, string reason)
  {
    var service = await ClassChartsAsync(request => (request.Method.Method, request.RequestUri.AbsolutePath) switch
    {
      ("GET", "/account/login") => new(HttpStatusCode.OK),
      ("POST", "/account/login") => new(status),
      ("GET", "/lesson") when status == HttpStatusCode.Found => new(HttpStatusCode.OK) { Content = new StringContent(lesson) },
      _ => throw new Xunit.Sdk.XunitException($"Unexpected request to {request.RequestUri}")
    });

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.IssueBehavioursAsync(new() { ["KS3"] = [Student] }, []));

    Assert.Contains(reason, error.Message);
  }

  [Fact]
  public async Task IssueBehaviours_TruncatedPupilName_SkipsIncompleteEntry()
  {
    var service = await ClassChartsAsync(request => (request.Method.Method, request.RequestUri.AbsolutePath) switch
    {
      ("GET", "/account/login") => new(HttpStatusCode.OK),
      ("POST", "/account/login") => new(HttpStatusCode.Found),
      ("GET", "/lesson") => new(HttpStatusCode.OK) { Content = new StringContent(Session) },
      ("POST", "/nolesson/loadpupils") => new(HttpStatusCode.OK)
      {
        Content = new StringContent("""{"lesson_pupil_id":41,"pupil_firstname":"Lee","pupil_lastname":"Ch""")
      },
      _ => throw new InvalidOperationException($"Unexpected request to {request.RequestUri}")
    });

    var counts = await service.IssueBehavioursAsync(new() { ["KS3"] = [Student] }, []);

    Assert.Equal((0, 0), counts);
  }

  [Fact]
  public async Task IssueBehaviours_PersistentClassChartsOutage_StopsAfterFourAttempts()
  {
    var attempts = 0;
    var service = await ClassChartsAsync(request =>
    {
      Assert.Equal(HttpMethod.Get, request.Method);
      Assert.Equal("/account/login", request.RequestUri.AbsolutePath);
      attempts++;
      return new(HttpStatusCode.ServiceUnavailable);
    });

    await Assert.ThrowsAsync<HttpRequestException>(() => service.IssueBehavioursAsync(new() { ["KS3"] = [Student] }, []));

    Assert.Equal(4, attempts);
  }

  [Theory]
  [InlineData("Hi", "10F")]
  [InlineData("KS3", "unassigned")]
  public async Task IssueBehaviours_UnmappedSubjectOrUnknownYear_SkipsClassChartsSubmission(string subject, string tutorGroup)
  {
    var service = await ClassChartsAsync(_ => throw new InvalidOperationException("Unexpected login"));

    var counts = await service.IssueBehavioursAsync(new() { [subject] = [new() { Id = 1, TutorGroup = tutorGroup }] }, []);

    Assert.Equal((0, 0), counts);
  }
}
