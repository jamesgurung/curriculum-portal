using System.Net.Mail;

namespace CurriculumPortal;

public sealed class AppOptions
{
  public string AdminEmails
  {
    get;
    set
    {
      field = value;
      AdminEmailAddresses = value?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) ?? [];
    }
  }
  internal IReadOnlyList<string> AdminEmailAddresses { get; private set; } = [];
  public int AssignmentCompletionHighThreshold { get; set; }
  public int AssignmentCompletionLowThreshold { get; set; }
  public string BrandAccentColour { get; set; }
  public string BrandColour { get; set; }
  public string BromcomApplicationId { get; set; }
  public string BromcomApplicationSecret { get; set; }
  public string BromcomSchoolId { get; set; }
  public string ClassChartsEmail { get; set; }
  public string ClassChartsPassword { get; set; }
  public int DailyTokenLimit { get; set; }
  public string DataControllerName { get; set; }
  public string DataProtectionBlobUri { get; set; }
  public string MicrosoftClientId { get; set; }
  public string MicrosoftClientSecret { get; set; }
  public string MicrosoftFoundryEndpoint { get; set; }
  public string MicrosoftSharePointSubdomain { get; set; }
  public string MicrosoftTeamsPrefix { get; set; }
  public string MicrosoftTenantId { get; set; }
  public string OpenAIAdminApiKey { get; set; }
  public string OpenAIApiKey { get; set; }
  public string OpenAIImageApiKey { get; set; }
  public string OpenAIImageModel { get; set; }
  public string OpenAIModel { get; set; }
  public string PrivacyNoticeUrl { get; set; }
  public string SchoolName { get; set; }
  public string StorageAccountConnectionString { get; set; }
  public string SyncApiKey { get; set; }
  public string Website { get; set; }

  public void Validate()
  {
    EnsureValue(DataControllerName, nameof(DataControllerName));
    EnsureValue(DataProtectionBlobUri, nameof(DataProtectionBlobUri));
    EnsureValue(BrandAccentColour, nameof(BrandAccentColour));
    EnsureValue(BrandColour, nameof(BrandColour));
    EnsureValue(MicrosoftClientId, nameof(MicrosoftClientId));
    EnsureValue(MicrosoftClientSecret, nameof(MicrosoftClientSecret));
    EnsureValue(MicrosoftSharePointSubdomain, nameof(MicrosoftSharePointSubdomain));
    EnsureValue(MicrosoftTeamsPrefix, nameof(MicrosoftTeamsPrefix));
    EnsureValue(MicrosoftTenantId, nameof(MicrosoftTenantId));
    EnsureValue(OpenAIApiKey, nameof(OpenAIApiKey));
    EnsureValue(OpenAIImageModel, nameof(OpenAIImageModel));
    EnsureValue(OpenAIModel, nameof(OpenAIModel));
    EnsureValue(PrivacyNoticeUrl, nameof(PrivacyNoticeUrl));
    EnsureValue(SchoolName, nameof(SchoolName));
    EnsureValue(StorageAccountConnectionString, nameof(StorageAccountConnectionString));
    EnsureValue(Website, nameof(Website));

    if (!Uri.TryCreate(DataProtectionBlobUri, UriKind.Absolute, out _))
      throw new InvalidOperationException($"{nameof(DataProtectionBlobUri)} is not a valid absolute URI.");

    if (!Uri.TryCreate(PrivacyNoticeUrl, UriKind.Absolute, out _))
      throw new InvalidOperationException($"{nameof(PrivacyNoticeUrl)} is not a valid absolute URI.");

    if (!string.IsNullOrWhiteSpace(MicrosoftFoundryEndpoint) && !Uri.TryCreate(MicrosoftFoundryEndpoint, UriKind.Absolute, out _))
      throw new InvalidOperationException($"{nameof(MicrosoftFoundryEndpoint)} is not a valid absolute URI.");

    if (AdminEmailAddresses.Count == 0 || AdminEmailAddresses.Any(email => !MailAddress.TryCreate(email, out var address) || address.Address != email))
      throw new InvalidOperationException($"{nameof(AdminEmails)} must contain one or more valid email addresses without display names.");

    if (AssignmentCompletionLowThreshold > AssignmentCompletionHighThreshold)
      throw new InvalidOperationException($"{nameof(AssignmentCompletionLowThreshold)} must be less than or equal to {nameof(AssignmentCompletionHighThreshold)}.");

    if (DailyTokenLimit < 0)
      throw new InvalidOperationException($"{nameof(DailyTokenLimit)} must not be negative.");

    if (DailyTokenLimit > 0)
      EnsureValue(OpenAIAdminApiKey, nameof(OpenAIAdminApiKey));
  }

  private static void EnsureValue(string value, string keyName)
  {
    if (string.IsNullOrWhiteSpace(value))
      throw new InvalidOperationException($"{keyName} is not configured.");
  }
}
