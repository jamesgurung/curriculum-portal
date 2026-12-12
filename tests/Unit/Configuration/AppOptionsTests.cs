using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Unit.Configuration;

[Trait("Category", "Unit")]
[Trait("Feature", "Configuration")]
public class AppOptionsTests
{
  [Theory]
  [InlineData(0, 0, null)]
  [InlineData(50, 50, null)]
  [InlineData(-1, 101, null)]
  [InlineData(50, 75, "budget-key")]
  public void Validate_ValidThresholdsAndBudget_AcceptsConfiguration(int low, int high, string adminKey)
  {
    var options = TestOptions.Create();
    options.AssignmentCompletionLowThreshold = low;
    options.AssignmentCompletionHighThreshold = high;
    options.DailyTokenLimit = adminKey is null ? 0 : 1;
    options.OpenAIAdminApiKey = adminKey;

    options.Validate();
  }

  [Theory]
  [InlineData(nameof(AppOptions.DataProtectionBlobUri), "relative")]
  [InlineData(nameof(AppOptions.MicrosoftClientId), null)]
  [InlineData(nameof(AppOptions.MicrosoftClientSecret), " ")]
  [InlineData(nameof(AppOptions.MicrosoftTenantId), " ")]
  [InlineData(nameof(AppOptions.PrivacyNoticeUrl), "relative")]
  [InlineData(nameof(AppOptions.MicrosoftFoundryEndpoint), "relative")]
  [InlineData(nameof(AppOptions.SchoolName), " ")]
  [InlineData(nameof(AppOptions.AdminEmails), " ")]
  [InlineData(nameof(AppOptions.AdminEmails), null)]
  [InlineData(nameof(AppOptions.AdminEmails), ", ,")]
  [InlineData(nameof(AppOptions.AdminEmails), "admin@example.test, invalid")]
  [InlineData(nameof(AppOptions.AdminEmails), "Admin <admin@example.test>")]
  public void Validate_InvalidSetting_IdentifiesSetting(string name, string value)
  {
    var options = TestOptions.Create();
    typeof(AppOptions).GetProperty(name).SetValue(options, value);

    Assert.Contains(name, Assert.Throws<InvalidOperationException>(options.Validate).Message);
  }

  [Theory]
  [InlineData(76, 75, 0, nameof(AppOptions.AssignmentCompletionLowThreshold))]
  [InlineData(0, 100, -1, nameof(AppOptions.DailyTokenLimit))]
  [InlineData(0, 100, 1, nameof(AppOptions.OpenAIAdminApiKey))]
  public void Validate_InconsistentLimits_IdentifiesSetting(int low, int high, int limit, string setting)
  {
    var options = TestOptions.Create();
    options.AssignmentCompletionLowThreshold = low;
    options.AssignmentCompletionHighThreshold = high;
    options.DailyTokenLimit = limit;

    Assert.Contains(setting, Assert.Throws<InvalidOperationException>(options.Validate).Message);
  }

  [Fact]
  public void Validate_AdminListWithEmptyEntries_AcceptsTrimmedAddresses()
  {
    var options = TestOptions.Create();
    options.AdminEmails = " , first@example.test , , second@example.test, ";

    options.Validate();

    Assert.Equal(["first@example.test", "second@example.test"], options.AdminEmailAddresses);
  }
}
