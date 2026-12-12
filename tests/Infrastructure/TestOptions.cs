namespace CurriculumPortal.Tests.Infrastructure;

internal static class TestOptions
{
  public static AppOptions Create() => new()
  {
    AdminEmails = "admin@example.test",
    BrandAccentColour = "#ffffff",
    BrandColour = "#000000",
    DataControllerName = "Example Trust",
    DataProtectionBlobUri = "https://storage.example.test/keys/key",
    MicrosoftClientId = "test-client",
    MicrosoftClientSecret = "test-secret",
    MicrosoftSharePointSubdomain = "example",
    MicrosoftTeamsPrefix = "Test",
    MicrosoftTenantId = "test-tenant",
    OpenAIApiKey = "test-key",
    OpenAIImageModel = "image-model",
    OpenAIModel = "text-model",
    PrivacyNoticeUrl = "https://school.example.test/privacy",
    SchoolName = "Example School",
    StorageAccountConnectionString = "UseDevelopmentStorage=true",
    Website = "https://school.example.test"
  };
}
