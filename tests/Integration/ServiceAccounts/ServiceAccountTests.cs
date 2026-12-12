using System.Net;
using System.Net.Http.Json;
using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Identity.Client;

namespace CurriculumPortal.Tests.Integration.ServiceAccounts;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "ServiceAccounts")]
public sealed class ServiceAccountTests : IDisposable
{
  private readonly StubHttpHandler _offline = new(_ => null);
  public void Dispose() => _offline.Dispose();

  private readonly TestStorage _storage = new();
  private static readonly Uri Redirect = new("https://school.example.test/serviceaccount");
  private readonly AppOptions _options = new() { MicrosoftClientId = "test-client", MicrosoftTenantId = "test-tenant" };

  [Fact]
  public async Task GetStatus_FirstVisit_PersistsAndReusesMicrosoftSignInRequest()
  {
    using var service = new ServiceAccountAuthService(_options, _storage.Blobs) { HttpClientFactory = _offline };
    var status = await service.GetStatusAsync(Redirect);
    var uri = new Uri(status.AuthorizationUrl);
    var query = QueryHelpers.ParseQuery(uri.Query);

    Assert.False(status.IsAuthenticated);
    Assert.Equal("https://login.microsoftonline.com/test-tenant/oauth2/v2.0/authorize", uri.GetLeftPart(UriPartial.Path));
    Assert.Equal("test-client", query["client_id"].ToString());
    Assert.Equal(Redirect.AbsoluteUri, query["redirect_uri"].ToString());
    Assert.Equal("Mail.Send offline_access", query["scope"].ToString());
    Assert.Equal("select_account", query["prompt"].ToString());
    Assert.False(string.IsNullOrWhiteSpace(query["state"].ToString()));

    using var nextVisit = new ServiceAccountAuthService(_options, _storage.Blobs) { HttpClientFactory = _offline };
    Assert.Equal(status.AuthorizationUrl, (await nextVisit.GetStatusAsync(Redirect)).AuthorizationUrl);
  }

  [Fact]
  public async Task CompleteAuthorization_StateFromPreviousLogin_RejectsSupersededCallback()
  {
    using var service = new ServiceAccountAuthService(_options, _storage.Blobs) { HttpClientFactory = _offline };
    var first = await service.GetStatusAsync(Redirect);
    var firstState = QueryHelpers.ParseQuery(new Uri(first.AuthorizationUrl).Query)["state"].ToString();
    var refreshed = await service.GetStatusAsync(Redirect, reauthenticate: true);
    Assert.NotEqual(first.AuthorizationUrl, refreshed.AuthorizationUrl);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.CompleteAuthorizationAsync("synthetic-code", firstState, Redirect));

    Assert.Contains("sign-in state was invalid", error.Message);
  }

  [Fact]
  public async Task CompleteAuthorization_ProviderRejectsCode_DoesNotAuthenticate()
  {
    var options = TestOptions.Create();
    options.MicrosoftTenantId = "00000000-0000-0000-0000-000000000001";
    var calls = 0;
    using var http = new StubHttpHandler(request =>
    {
      if (request.Method == HttpMethod.Get)
      {
        Assert.Equal("https://login.microsoftonline.com/common/discovery/instance", request.RequestUri.GetLeftPart(UriPartial.Path));
        return new(HttpStatusCode.OK)
        {
          Content = JsonContent.Create(new
          {
            tenant_discovery_endpoint = $"https://login.microsoftonline.com/{options.MicrosoftTenantId}/v2.0/.well-known/openid-configuration",
            metadata = Array.Empty<object>()
          })
        };
      }
      Assert.Equal(HttpMethod.Post, request.Method);
      Assert.Equal($"https://login.microsoftonline.com/{options.MicrosoftTenantId}/oauth2/v2.0/token", request.RequestUri.AbsoluteUri);
      calls++;
      return new(HttpStatusCode.BadRequest)
      {
        Content = JsonContent.Create(new { error = "invalid_grant", error_description = "Synthetic invalid code" })
      };
    });
    using var service = new ServiceAccountAuthService(options, _storage.Blobs) { HttpClientFactory = http };
    var status = await service.GetStatusAsync(Redirect);
    var state = QueryHelpers.ParseQuery(new Uri(status.AuthorizationUrl).Query)["state"].ToString();

    var error = await Assert.ThrowsAnyAsync<MsalServiceException>(() =>
      service.CompleteAuthorizationAsync("synthetic-code", state, Redirect));

    Assert.Equal("invalid_grant", error.ErrorCode);
    Assert.Equal(1, calls);
    Assert.False((await service.GetStatusAsync(Redirect)).IsAuthenticated);
  }

  [Theory]
  [InlineData("{}", "service account is not authenticated")]
  [InlineData("""{"cacheBase64":"AA==","redirectUri":"https://school.example.test","scopes":"Mail.Read"}""", "service account is not authenticated")]
  [InlineData("""{"cacheBase64":"AA==","redirectUri":"https://school.example.test","scopes":"Mail.Send offline_access"}""", "missing its account identifier")]
  public async Task GetMailAccessToken_IncompleteState_ExplainsReauthentication(string json, string reason)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    await _storage.Blobs.GetBlobContainerClient("config").GetBlobClient("serviceaccount.json").UploadAsync(BinaryData.FromString(json), true, cancellationToken);
    using var service = new ServiceAccountAuthService(_options, _storage.Blobs) { HttpClientFactory = _offline };

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => service.GetMailAccessTokenAsync(cancellationToken));

    Assert.Contains(reason, error.Message);
    Assert.Contains("/serviceaccount", error.Message);
  }

  [Fact]
  public async Task GetStatus_AuthenticatedState_ShowsStoredRefreshExpiry()
  {
    var state = """{"cacheBase64":"AA==","scopes":"Mail.Send offline_access","refreshTokenExpiresUtc":"2030-03-04T00:00:00Z"}""";
    await _storage.Blobs.GetBlobContainerClient("config").GetBlobClient("serviceaccount.json").UploadAsync(BinaryData.FromString(state), true, TestContext.Current.CancellationToken);
    using var service = new ServiceAccountAuthService(_options, _storage.Blobs) { HttpClientFactory = _offline };

    var status = await service.GetStatusAsync(Redirect);

    Assert.True(status.IsAuthenticated);
    Assert.Null(status.AuthorizationUrl);
    Assert.Equal(new DateTime(2030, 3, 4, 0, 0, 0, DateTimeKind.Utc), status.RefreshTokenExpiresUtc);
    Assert.Equal(status.RefreshTokenExpiresUtc, await service.GetRefreshTokenExpiryAsync());
  }
}
