using System.Net;
using System.Text.Json;
using BromcomEssentials;
using CurriculumPortal.Tests.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Integration.BromcomAssessments;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "BromcomAssessments")]
public class BromcomAssessmentTests
{
  private readonly TestStorage _storage = new();

  [Fact]
  public async Task Refresh_ColumnsAndDuplicateResults_CachesSupportedColumnsAndDistinctClassCompletions()
  {
    var config = await _storage.LoadConfigAsync(students: """
      Id,Email,FirstName,LastName,Classes,TutorGroup,PupilPremium
      17,sam@example.test,Sam,Lee,8A/Mu1,8A,false
      18,ash@example.test,Ash,Finch,8A/Mu1,8A,false
      """);
    var paths = new List<string>();
    using var handler = new StubHttpHandler(request =>
    {
      paths.Add(request.RequestUri.AbsolutePath);
      var json = request.RequestUri.AbsolutePath switch
      {
        "/v2/AssociationAssessmentColumns" => """
          {"success":true,"data":[
            {"assessmentTypeId":31,"assessmentTypeName":"Topic A","termName":"Autumn","subjectName":"Music","yearGroupName":"8"},
            {"assessmentTypeId":32,"assessmentTypeName":"Mock B","termName":"Winter","subjectName":"Art","yearGroupName":"9"},
            {"assessmentTypeId":33,"assessmentTypeName":"Term grade","termName":"Autumn","subjectName":"Maths","yearGroupName":"8"},
            {"assessmentTypeId":34,"assessmentTypeName":"Topic B","termName":"Spring|term","subjectName":"Science","yearGroupName":"8"}
          ]}
          """,
        "/v2/AssociationAssessmentResultsRaw" => """
          {"success":true,"data":[
            {"studentId":17,"studentResultId":1,"assessmentTypeName":"Topic A","termName":"Autumn","subjectName":"Music","yearGroupName":"8","result":"A"},
            {"studentId":17,"studentResultId":2,"assessmentTypeName":"Topic A","termName":"Autumn","subjectName":"Music","yearGroupName":"8","result":"B"}
          ]}
          """,
        _ => throw new InvalidOperationException($"Unexpected request to {request.RequestUri.AbsolutePath}")
      };
      return new(HttpStatusCode.OK) { Content = new StringContent(json) };
    });
    using var http = handler.CreateClient("bromcom");
    using var service = new BromcomAssessmentService(_storage.Blobs, new SchoolBromcomClient("test", "sample", 99, http), config, NullLogger<BromcomAssessmentService>.Instance);

    await service.RefreshAsync(TestContext.Current.CancellationToken);

    Assert.Equal(["/v2/AssociationAssessmentColumns", "/v2/AssociationAssessmentResultsRaw"], paths);
    Assert.Equal(["Art", "Music"], service.Subjects);
    Assert.Equal([31, 32], service.AssessmentColumns.Select(c => c.Id.Value).Order());
    var blob = _storage.Blobs.GetBlobContainerClient("cache").GetBlobClient("bromcom-assessments.json");
    var content = (await blob.DownloadContentAsync(TestContext.Current.CancellationToken)).Value.Content;
    using var cache = JsonDocument.Parse(content);
    var completion = Assert.Single(cache.RootElement.GetProperty("assessmentCompletions").EnumerateArray());
    Assert.Equal("8A/Mu1", completion.GetProperty("className").GetString());
    Assert.Equal("Music|8|Autumn|31", completion.GetProperty("column").GetString());
    Assert.Equal(1, completion.GetProperty("completed").GetInt32());
    Assert.Equal(2, completion.GetProperty("total").GetInt32());
  }

  [Fact]
  public async Task Load_FreshCache_LimitsProgressToMatchingColumnsAndVisibleClasses()
  {
    var token = TestContext.Current.CancellationToken;
    var cache = CreateCache();
    await StoreAsync(cache);
    var requests = 0;
    using var handler = new StubHttpHandler(_ =>
    {
      requests++;
      return new(HttpStatusCode.BadRequest);
    });
    using var http = handler.CreateClient("bromcom");
    using var service = new BromcomAssessmentService(_storage.Blobs, new("test", "sample", 99, http),
      await _storage.LoadConfigAsync(), NullLogger<BromcomAssessmentService>.Instance);
    var course = new CourseEntity { SubjectCode = "Mu", BromcomSubject = " Music " };
    var unit = new UnitEntity { YearGroup = 8, BromcomColumn = "music|8| autumn |31" };

    await service.LoadAsync(token);

    Assert.Equal(0, requests);
    var progress = service.GetCompletionProgress(course, unit);
    Assert.Equal(33, progress.Percentage);
    Assert.Equal(cache.UpdatedAtUtc, progress.UpdatedAt);
    Assert.Equal("8A/Mu1", Assert.Single(progress.EnteredClasses).Name);
    var behind = Assert.Single(progress.NotEnteredClasses);
    Assert.Equal(("8B/Mu2", 1, 4), (behind.Name, behind.Completed, behind.Total));
    var restricted = service.GetCompletionProgress(course, unit, new HashSet<string> { "8A/Mu1" });
    Assert.Equal(50, restricted.Percentage);
    Assert.Empty(restricted.NotEnteredClasses);
    Assert.Null(service.GetCompletionProgress(course, unit, new HashSet<string>()));
  }

  [Theory]
  [InlineData("Music|8|Autumn")]
  [InlineData("Music|eight|Autumn|31")]
  [InlineData("Music|8|Autumn|bad")]
  [InlineData("Music|9|Autumn|31")]
  [InlineData("Maths|8|Autumn|31")]
  [InlineData("Music|8|Spring|31")]
  [InlineData("Music|8|Autumn|32")]
  public async Task GetCompletionProgress_InvalidOrMismatchedColumn_ReturnsNoProgress(string column)
  {
    await StoreAsync(CreateCache());
    using var handler = new StubHttpHandler(_ => null);
    using var http = handler.CreateClient("bromcom");
    using var service = new BromcomAssessmentService(_storage.Blobs, new("test", "sample", 99, http),
      await _storage.LoadConfigAsync(), NullLogger<BromcomAssessmentService>.Instance);
    var course = new CourseEntity { SubjectCode = "Mu", BromcomSubject = " Music " };
    await service.LoadAsync(TestContext.Current.CancellationToken);

    Assert.Null(service.GetCompletionProgress(course, new() { YearGroup = 8, BromcomColumn = column }));
  }

  [Theory]
  [InlineData("missing", false)]
  [InlineData("corrupt", false)]
  [InlineData("old-version", false)]
  [InlineData("previous-year", false)]
  [InlineData("expired", true)]
  public async Task Load_ProviderUnavailable_PreservesOnlyCompatibleFallback(string state, bool retained)
  {
    var cache = CreateCache();
    if (state == "old-version") cache.Version--;
    if (state == "previous-year") cache.AcademicYearStart--;
    if (state == "expired") cache.UpdatedAtUtc = DateTimeOffset.UnixEpoch;
    if (state != "missing") await StoreAsync(cache, state == "corrupt");
    var paths = new List<string>();
    using var handler = new StubHttpHandler(request =>
    {
      paths.Add(request.RequestUri.AbsolutePath);
      return new(HttpStatusCode.BadRequest) { Content = new StringContent("""{"success":false}""") };
    });
    using var http = handler.CreateClient("bromcom");
    using var service = new BromcomAssessmentService(_storage.Blobs, new("test", "sample", 99, http),
      await _storage.LoadConfigAsync(), NullLogger<BromcomAssessmentService>.Instance);

    await service.LoadAsync(TestContext.Current.CancellationToken);

    Assert.Equal(["/v2/AssociationAssessmentColumns"], paths);
    if (retained) Assert.Equal("Music", Assert.Single(service.Subjects));
    else Assert.Empty(service.Subjects);
  }

  private Task<Azure.Response<Azure.Storage.Blobs.Models.BlobContentInfo>> StoreAsync(BromcomAssessmentCache cache, bool corrupt = false) =>
    _storage.Blobs.GetBlobContainerClient("cache").GetBlobClient("bromcom-assessments.json").UploadAsync(
      BinaryData.FromString(corrupt ? "{" : JsonSerializer.Serialize(cache, JsonDefaults.CamelCase)), true, TestContext.Current.CancellationToken);

  private static BromcomAssessmentCache CreateCache()
  {
    var today = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("GMT Standard Time"));
    const string column = "Music|8|Autumn|31";
    return new()
    {
      Version = 2,
      AcademicYearStart = today.Month >= 9 ? today.Year : today.Year - 1,
      UpdatedAtUtc = DateTimeOffset.UtcNow,
      AssessmentColumns = [new() { Id = 31, Type = "Topic A", Subject = "Music", YearGroup = 8, Term = "Autumn" }],
      AssessmentCompletions = [
        new() { Column = column, ClassName = "8A/Mu1", Completed = 1, Total = 2 },
        new() { Column = column, ClassName = "8B/Mu2", Completed = 1, Total = 4 },
        new() { Column = column, ClassName = "8A/Mu3", Total = 0 },
        new() { Column = column, ClassName = "8A/Ma1", Completed = 3, Total = 3 },
        new() { Column = column, ClassName = "9A/Mu1", Completed = 3, Total = 3 },
        new() { Column = "Music|8|Spring|32", ClassName = "8A/Mu1", Completed = 3, Total = 3 }
      ]
    };
  }

  [Fact]
  public async Task Refresh_UnconfiguredProvider_ReportsFailureAfterOptionalLoad()
  {
    using var service = new BromcomAssessmentService(_storage.Blobs, null, await _storage.LoadConfigAsync(), NullLogger<BromcomAssessmentService>.Instance);

    await service.LoadAsync(TestContext.Current.CancellationToken);
    Assert.False(service.IsConfigured);
    Assert.Empty(service.Subjects);
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.RefreshAsync(TestContext.Current.CancellationToken));
    Assert.Equal("Bromcom is not configured.", error.Message);
  }
}
