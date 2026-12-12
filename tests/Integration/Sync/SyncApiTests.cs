using System.IO.Pipelines;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CurriculumPortal.Tests.Integration.Sync;

[Trait("Category", "Integration")]
[Trait("Feature", "Sync")]
public sealed class SyncApiTests(AppFactory factory) : IClassFixture<AppFactory>
{
  private const string Header = "Id,Email,FirstName,LastName,Classes";
  private const string Teachers = Header + "\n31,new-staff@example.test,New,Staff,8A/Ma";
  private const string Students = Header + "\n32,new-pupil@example.test,New,Pupil,8A/Ma";

  [Theory]
  [InlineData("PUT", "/api/users")]
  [InlineData("GET", "/api/completion/2001-01-01")]
  public async Task RequestSync_WrongApiKey_ReturnsUnauthorised(string method, string path)
  {
    using var client = factory.NewClient();
    using var request = new HttpRequestMessage(new HttpMethod(method), path);
    request.Headers.Add("X-Api-Key", "wrong-key");

    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Theory]
  [InlineData("PUT", "/api/users")]
  [InlineData("GET", "/api/completion/2001-01-01")]
  public async Task RequestSync_NoConfiguredApiKey_ReturnsConflict(string method, string path)
  {
    var options = factory.Services.GetRequiredService<AppOptions>();
    var originalKey = options.SyncApiKey;
    try
    {
      options.SyncApiKey = null;
      using var client = factory.NewClient();
      using var request = new HttpRequestMessage(new HttpMethod(method), path);
      request.Headers.Add("X-Api-Key", "fixture-sync-key");

      using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);

      Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    }
    finally
    {
      options.SyncApiKey = originalKey;
    }
  }

  [Theory]
  [InlineData(null, null)]
  [InlineData("students", "")]
  [InlineData("other", "Id,Email")]
  [InlineData("teachers", "Id,Email")]
  public async Task ImportRosters_InvalidFilePair_RejectsUploadBeforeWriting(string secondField, string secondBody)
  {
    using var form = new MultipartFormDataContent { { new StringContent("updated"), "teachers", "teachers.csv" } };
    if (secondField is not null) form.Add(new StringContent(secondBody), secondField, "students.csv");

    await AssertUploadRejectedAsync(form);
  }

  [Theory]
  [InlineData(" ", Students, "teachers.csv")]
  [InlineData(Header, Students, "teachers.csv")]
  [InlineData(Teachers, Header, "students.csv")]
  [InlineData(Header + "\n31,,New,Staff,8A/Ma", Students, "teachers.csv")]
  [InlineData(Teachers, Header + "\n32, ,New,Pupil,8A/Ma", "students.csv")]
  [InlineData(Teachers + "\n31,other@example.test,First,Last,", Students, "duplicate teacher IDs")]
  [InlineData(Teachers, "Id,Classes\n32,8A/Ma", "students.csv")]
  [InlineData("Id,Email\n31,new-staff@example.test", Students, "teachers.csv")]
  [InlineData(Teachers, Header + ",EMAIL\n32,new-pupil@example.test,New,Pupil,8A/Ma,", "duplicate column")]
  [InlineData(Teachers + "\n33,other@example.test,First,Last,\"8A/Ma", Students, "CSV format")]
  [InlineData(Teachers, Students + "\n33,other@example.test,First,Last", "CSV format")]
  [InlineData(Teachers, Students + "\nbad,other@example.test,First,Last,", "integer Id")]
  [InlineData(Teachers, Students + "\n32,other@example.test,First,Last,", "duplicate student IDs")]
  [InlineData(Teachers, Students + "\n34, NEW-STAFF@example.test ,First,Last,", "unique")]
  [InlineData(Teachers + "\n34,NEW-STAFF@example.test,First,Last,", Students, "unique")]
  public async Task ImportRosters_InvalidRosterData_PreservesBothRosters(string teachers, string students, string error)
  {
    using var form = new MultipartFormDataContent
    {
      { new StringContent(teachers), "teachers", "teachers.csv" },
      { new StringContent(students), "students", "students.csv" }
    };

    await AssertUploadRejectedAsync(form, error);
  }

  [Theory]
  [InlineData(null)]
  [InlineData("text/plain")]
  [InlineData("multipart/form-data")]
  [InlineData("multipart/form-data; boundary=rost")]
  [InlineData("multipart/form-data; boundary=roster")]
  public async Task ImportRosters_InvalidOrTruncatedForm_RejectsUploadBeforeWriting(string contentType)
  {
    using var content = new StringContent("--roster\r\nContent-Disposition: form-data; name=\"teachers\"; filename=\"teachers.csv\"\r\n\r\nupdated");
    content.Headers.ContentType = contentType is null ? null : MediaTypeHeaderValue.Parse(contentType);

    await AssertUploadRejectedAsync(content);
  }

  [Theory]
  [InlineData(StatusCodes.Status400BadRequest)]
  [InlineData(StatusCodes.Status413PayloadTooLarge)]
  public async Task ImportRosters_RejectedRequestBody_PreservesHttpStatus(int status)
  {
    var result = await SendFailedUploadAsync(new BadHttpRequestException("Invalid request body.", status));

    Assert.Equal(status, result.Response.StatusCode);
  }

  [Fact]
  public async Task ImportRosters_BufferingFails_ReportsServerError()
  {
    var error = new IOException("Temporary storage unavailable.");
    var result = await SendFailedUploadAsync(error);

    Assert.Equal(StatusCodes.Status500InternalServerError, result.Response.StatusCode);
  }

  private async Task<HttpContext> SendFailedUploadAsync(IOException error)
  {
    var body = new Pipe();
    await body.Writer.CompleteAsync(error);
    await using var stream = body.Reader.AsStream();

    return await factory.Server.SendAsync(context =>
    {
      context.Request.Scheme = "https";
      context.Request.Method = HttpMethods.Put;
      context.Request.Path = "/api/users";
      context.Request.Headers["X-Api-Key"] = "fixture-sync-key";
      context.Request.ContentType = "multipart/form-data; boundary=roster";
      context.Request.Body = stream;
    }, TestContext.Current.CancellationToken);
  }

  private async Task AssertUploadRejectedAsync(HttpContent form, string error = null)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var config = factory.Services.GetRequiredService<ConfigService>();
    var teachers = config.Teachers;
    var students = config.Students;
    var index = config.UsersByEmail;
    var originalTeachers = await config.ReadBlobAsync("teachers.csv", cancellationToken);
    var originalStudents = await config.ReadBlobAsync("students.csv", cancellationToken);
    using var client = factory.NewClient();
    client.DefaultRequestHeaders.Add("X-Api-Key", "fixture-sync-key");

    using var response = await client.PutAsync("/api/users", form, cancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    if (error is not null) Assert.Contains(error, await response.Content.ReadFromJsonAsync<string>(cancellationToken));
    Assert.Equal(originalTeachers, await config.ReadBlobAsync("teachers.csv", cancellationToken));
    Assert.Equal(originalStudents, await config.ReadBlobAsync("students.csv", cancellationToken));
    Assert.Same(teachers, config.Teachers);
    Assert.Same(students, config.Students);
    Assert.Same(index, config.UsersByEmail);
  }

  [Fact]
  public async Task ImportRosters_ValidCsvPair_PersistsAndReloadsBothRosters()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    const string students = Students + "\n33,,No,Email,8A/Ma";
    var config = factory.Services.GetRequiredService<ConfigService>();
    var originalTeachers = await config.ReadBlobAsync("teachers.csv", cancellationToken);
    var originalStudents = await config.ReadBlobAsync("students.csv", cancellationToken);
    using var client = factory.NewClient();
    client.DefaultRequestHeaders.Add("X-Api-Key", "fixture-sync-key");
    using var form = new MultipartFormDataContent
    {
      { new StringContent(Teachers), "teachers", "teachers.csv" },
      { new StringContent(students), "students", "students.csv" }
    };
    try
    {
      using var response = await client.PutAsync("/api/users", form, cancellationToken);

      Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
      Assert.Equal(Teachers, await config.ReadBlobAsync("teachers.csv", cancellationToken));
      Assert.Equal(students, await config.ReadBlobAsync("students.csv", cancellationToken));
      Assert.Equal("new-staff@example.test", Assert.Single(config.Teachers).Email);
      Assert.Equal("new-pupil@example.test", Assert.Single(config.Students).Email);
    }
    finally
    {
      await config.UpdateDataFileAsync("teachers.csv", originalTeachers);
      await config.UpdateDataFileAsync("students.csv", originalStudents);
      await config.ReloadAsync();
    }
  }

  [Theory]
  [InlineData("2999-12-31")]
  [InlineData("bad-date")]
  public async Task GetCompletion_InvalidDeadline_ReturnsBadRequest(string deadline)
  {
    using var client = factory.NewClient();
    client.DefaultRequestHeaders.Add("X-Api-Key", "fixture-sync-key");

    using var response = await client.GetAsync($"/api/completion/{deadline}", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
  }

  [Fact]
  public async Task GetCompletion_PastDateWithNoAssignments_ReturnsZeroTotals()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient();
    client.DefaultRequestHeaders.Add("X-Api-Key", "fixture-sync-key");

    using var response = await client.GetAsync("/api/completion/2001-01-01", cancellationToken);

    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
    Assert.Equal("2001-01-01", result.GetProperty("dueDate").GetString());
    Assert.Equal(0, result.GetProperty("completedQuestions").GetInt32());
    Assert.Equal(0, result.GetProperty("totalQuestions").GetInt32());
  }
}
