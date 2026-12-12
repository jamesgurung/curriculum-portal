using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.PublicInformation;

[Collection<ReadOnlyPortal>]
[Trait("Category", "Integration")]
[Trait("Feature", "PublicInformation")]
public class PublicInformationTests(AppFactory portal)
{
  [Fact]
  public async Task OpenPrivacy_Anonymous_ShowsSchoolControllerAndNotice()
  {
    using var client = portal.NewClient();
    var page = await client.GetStringAsync("/privacy", TestContext.Current.CancellationToken);

    Assert.Contains("Example Trust", page);
    Assert.Contains("href=\"https://school.example.test/privacy\"", page);
  }

  [Fact]
  public async Task OpenDenied_Anonymous_ShowsAccessDeniedPage()
  {
    using var client = portal.NewClient();
    var page = await client.GetStringAsync("/denied", TestContext.Current.CancellationToken);

    Assert.Contains("You do not have permission to view this page.", page);
  }
}
