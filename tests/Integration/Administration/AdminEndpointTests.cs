using System.IO.Compression;
using System.Net;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Administration;

[Trait("Category", "Integration"), Trait("Feature", "Administration")]
public sealed class AdminEndpointTests(AppFactory factory) : IClassFixture<AppFactory>
{
  [Theory]
  [InlineData("error=private-error")]
  [InlineData("code=private-code&state=stale")]
  public async Task ServiceAccount_FailedOrStaleCallback_OffersReauthenticationWithoutEchoingInputs(string query)
  {
    var token = TestContext.Current.CancellationToken;
    using var admin = factory.NewClient(Roles.Admin);
    var start = await admin.GetStringAsync("/serviceaccount", token);
    Assert.Contains("Sign in with Microsoft", start);

    var html = await admin.GetStringAsync("/serviceaccount?" + query, token);

    Assert.Contains("status-error", html);
    Assert.Contains("/serviceaccount?reauth=true", html);
    Assert.DoesNotContain("private-", html);
  }

  [Fact]
  public async Task ServiceAccount_CallbackWithoutState_ReportsInvalidSignIn()
  {
    using var admin = factory.NewClient(Roles.Admin);

    var html = await admin.GetStringAsync("/serviceaccount?code=synthetic", TestContext.Current.CancellationToken);

    Assert.Contains("sign-in state was invalid", html);
    Assert.Contains("/serviceaccount?reauth=true", html);
  }

  [Fact]
  public async Task OpenReports_CourseLeader_SeesOwnedUnitsAndUnavailableAssessmentLinks()
  {
    var token = TestContext.Current.CancellationToken;
    var other = await CourseEditorScenario.CreateAsync(factory, "restricted-reports", "admin@example.test");
    using var teacher = factory.NewClient(Roles.Teacher);

    var audit = await teacher.GetStringAsync("/courses/audit", token);
    var data = await teacher.GetStringAsync("/courses/data", token);

    Assert.Contains("Equations", audit);
    Assert.Contains("Linked scheme of work", audit);
    Assert.DoesNotContain((await other.ReadUnitAsync()).Title, audit);
    Assert.Contains("Equations", data);
    Assert.Contains("7A/Ma", data);
    Assert.Contains("Missing or invalid assessment link", data);
    Assert.DoesNotContain("First unit", data);
  }

  [Fact]
  public async Task DownloadBackup_Admin_ReturnsDatedZipWithExportedData()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient(Roles.Admin);
    using var response = await client.GetAsync("/backup", cancellationToken);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("application/zip", response.Content.Headers.ContentType.MediaType);
    Assert.Matches(@"^curriculumportal-\d{4}-\d{2}-\d{2}\.zip$", response.Content.Headers.ContentDisposition.FileNameStar);
    using var archive = new ZipArchive(await response.Content.ReadAsStreamAsync(cancellationToken));
    Assert.NotNull(archive.GetEntry("tables/courses.csv"));
    Assert.NotNull(archive.GetEntry("blobs/config/teachers.csv"));
  }

  [Fact]
  public async Task RefreshBromcom_Unconfigured_ReturnsConflict()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient(Roles.Admin);
    using var response = await client.GetAsync("/bromcom/assessments/refresh", cancellationToken);
    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    Assert.Equal("Bromcom is not configured.", await response.Content.ReadFromJsonAsync<string>(cancellationToken));
  }

  [Fact]
  public async Task Refresh_ChangedSchoolLogo_ReloadsVisibleImage()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient(Roles.Admin);
    var logo = factory.Storage.Blobs.GetBlobContainerClient("config").GetBlobClient("school-logo.png");
    var original = (await logo.DownloadContentAsync(cancellationToken)).Value.Content;
    try
    {
      await logo.UploadAsync(BinaryData.FromString("new logo"), overwrite: true, cancellationToken);
      using var refresh = await client.GetAsync("/refresh", cancellationToken);
      Assert.Equal(HttpStatusCode.OK, refresh.StatusCode);
      Assert.Equal("new logo", await client.GetStringAsync("/images/school-logo.png", cancellationToken));
    }
    finally
    {
      await logo.UploadAsync(original, overwrite: true, cancellationToken);
      using var refresh = await client.GetAsync("/refresh", cancellationToken);
      refresh.EnsureSuccessStatusCode();
    }
  }
}
