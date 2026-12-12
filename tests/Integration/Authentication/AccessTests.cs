using System.Net;
using System.Security.Claims;
using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;

namespace CurriculumPortal.Tests.Integration.Authentication;

[Collection<ReadOnlyPortal>]
[Trait("Category", "Integration"), Trait("Feature", "Authentication")]
public sealed class AccessTests(AppFactory factory)
{
  private CookieAuthenticationOptions Cookies => factory.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies");

  [Theory]
  [InlineData(null, "/")]
  [InlineData("/courses", "/courses")]
  [InlineData("~/courses", "/courses")]
  [InlineData("/courses/a%2Fb?key=a%26b&key=c+d&next=%2F", "/courses/a%2Fb?key=a%26b&key=c+d&next=%2F")]
  [InlineData("https://other.example.test/", "/")]
  [InlineData("//other.example.test", "/")]
  [InlineData("/\\other.example.test", "/")]
  [InlineData("%2F%2Fother.example.test", "/")]
  public async Task Login_ReturnPath_ChallengesMicrosoftWithLocalDestination(string path, string expected)
  {
    using var client = factory.NewClient();
    var url = path is null ? "/login" : QueryHelpers.AddQueryString("/login", "path", path);
    using var response = await client.GetAsync(url, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    var location = response.Headers.Location;
    Assert.Equal("https://identity.example.test/authorize", location.GetLeftPart(UriPartial.Path));
    var parameters = QueryHelpers.ParseQuery(location.Query);
    Assert.Equal("select_account", parameters["prompt"].ToString());
    Assert.Equal("code", parameters["response_type"].ToString());
    var options = factory.Services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("Microsoft");
    var properties = options.StateDataFormat.Unprotect(parameters["state"].ToString());
    Assert.Equal(expected, properties.RedirectUri);
    Assert.True(properties.AllowRefresh);
    Assert.True(properties.IsPersistent);
  }

  [Theory]
  [InlineData(null, "/courses")]
  [InlineData(Roles.Teacher, "/courses")]
  [InlineData(Roles.Admin, "/courses")]
  [InlineData(Roles.Student, "/assignments")]
  public async Task OpenHome_VisitorRole_RedirectsToLandingPage(string role, string destination)
  {
    using var client = factory.NewClient(role);
    using var response = await client.GetAsync("/", TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal(destination, response.Headers.Location.OriginalString);
  }

  [Theory]
  [InlineData("/assignments")]
  [InlineData("/assessments")]
  [InlineData("/backup")]
  [InlineData("/impersonate/student@example.test")]
  public async Task OpenBrowserDestination_Anonymous_RedirectsToLoginWithReturnPath(string path)
  {
    using var client = factory.NewClient();
    using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
    Assert.Equal("/login", response.Headers.Location.AbsolutePath);
    Assert.Equal(path, QueryHelpers.ParseQuery(response.Headers.Location.Query)["path"].ToString());
  }

  [Theory]
  [InlineData("GET", "/refresh")]
  [InlineData("GET", "/courses/algebra/build/summary")]
  [InlineData("POST", "/assignments/algebra/year-7/2020-01-06/submit")]
  [InlineData("DELETE", "/courses/algebra/unit/build")]
  public async Task CallApi_Anonymous_ReturnsUnauthorized(string method, string path)
  {
    using var client = factory.NewClient();
    using var request = new HttpRequestMessage(new HttpMethod(method), path);
    using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Theory]
  [InlineData("removed", AuthConfig.AuthVersion)]
  [InlineData(Roles.Student, null)]
  [InlineData(Roles.Student, "0")]
  public async Task ValidateCookie_RemovedUserOrInvalidVersion_RejectsFreshSession(string role, string version)
  {
    using var client = factory.NewClient(role, version);

    using var response = await client.PostAsync("/bonus-quiz/submit", null, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    var cookies = SetCookieHeaderValue.ParseList([.. response.Headers.GetValues("Set-Cookie")]);
    Assert.Empty(Assert.Single(cookies, c => c.Name == Cookies.Cookie.Name).Value.ToString());
  }

  [Theory]
  [InlineData(null)]
  [InlineData("Teacher:99")]
  [InlineData("Student:2")]
  public async Task ValidateCookie_MissingOrReassignedId_RejectsKnownEmail(string id)
  {
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "teacher@example.test"),
      new Claim(ClaimTypes.Version, AuthConfig.AuthVersion)], "Cookies");
    if (id is not null) identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, id));
    var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), "Cookies");
    using var client = factory.NewClient();
    client.DefaultRequestHeaders.Add("Cookie", $"{Cookies.Cookie.Name}={Cookies.TicketDataFormat.Protect(ticket)}");

    using var response = await client.GetAsync("/refresh", TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
  }

  [Theory]
  [InlineData("student@example.test", Roles.Teacher, 0, HttpStatusCode.Forbidden)]
  [InlineData("teacher@example.test", Roles.Student, 0, HttpStatusCode.Redirect)]
  [InlineData("teacher@example.test", Roles.Student, 2, HttpStatusCode.Redirect)]
  [InlineData("teacher@example.test", Roles.Student, null, HttpStatusCode.Redirect)]
  public async Task OpenAssessments_StaleRoles_UsesCurrentAccessAndOnlyWritesDueCookies(
    string email, string previousRole, int? ageDays, HttpStatusCode expected)
  {
    var id = factory.Services.GetRequiredService<ConfigService>().UsersByEmail[email].DirectoryId;
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, email), new Claim(ClaimTypes.Role, previousRole),
      new Claim(ClaimTypes.NameIdentifier, id),
      new Claim(ClaimTypes.Version, AuthConfig.AuthVersion)], "Cookies");
    var now = Cookies.TimeProvider.GetUtcNow();
    DateTimeOffset? issued = ageDays.HasValue ? now.AddDays(-ageDays.Value) : null;
    var properties = new AuthenticationProperties { IssuedUtc = issued, ExpiresUtc = issued + Cookies.ExpireTimeSpan };
    var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), properties, "Cookies");
    using var client = factory.NewClient();
    client.DefaultRequestHeaders.Add("Cookie", $"{Cookies.Cookie.Name}={Cookies.TicketDataFormat.Protect(ticket)}");

    using var response = await client.GetAsync("/assessments", TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    if (ageDays == 0)
    {
      Assert.False(response.Headers.Contains("Set-Cookie"));
      return;
    }
    var cookie = SetCookieHeaderValue.Parse(Assert.Single(response.Headers.GetValues("Set-Cookie")));
    Assert.Equal(Cookies.Cookie.Name, cookie.Name.ToString());
    var renewed = Cookies.TicketDataFormat.Unprotect(cookie.Value.ToString());
    Assert.Equal(TimeSpan.FromDays(60), renewed.Properties.ExpiresUtc - renewed.Properties.IssuedUtc);
    Assert.True(renewed.Principal.IsInRole(Roles.Teacher));
    Assert.False(renewed.Principal.IsInRole(Roles.Student));
    Assert.Equal(AuthConfig.AuthVersion, renewed.Principal.FindFirstValue(ClaimTypes.Version));
  }

  [Theory]
  [InlineData(Roles.Student, "/assessments")]
  [InlineData(Roles.Student, "/courses/audit")]
  [InlineData(Roles.Student, "/courses/data")]
  [InlineData(Roles.Student, "/courses/algebra/unit/build")]
  [InlineData(Roles.Student, "/courses/algebra/unit/build/recordsheets")]
  [InlineData(Roles.Student, "/courses/algebra/evaluation")]
  [InlineData(Roles.Student, "/leaderboard")]
  [InlineData(Roles.Teacher, "/courses/evaluations")]
  [InlineData(Roles.Teacher, "/exemptions")]
  [InlineData(Roles.Teacher, "/backup")]
  [InlineData(Roles.Teacher, "/impersonate/student@example.test")]
  [InlineData(Roles.Teacher, "/serviceaccount")]
  [InlineData(Roles.Teacher, "/bromcom/assessments/refresh")]
  [InlineData(Roles.Teacher, "/assignments/set")]
  [InlineData(Roles.Teacher, "/courses/build/ai/generateimages")]
  [InlineData(Roles.Teacher, "/bonus-quiz")]
  [InlineData(Roles.Teacher, "/assignments/algebra/year-7/2020-01-06")]
  public async Task OpenRestrictedFeature_WrongRole_ReturnsForbidden(string role, string path)
  {
    using var client = factory.NewClient(role);
    using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
  }

  [Theory]
  [InlineData(Roles.Student, "/assignments/algebra/year-7/2020-01-06/submit")]
  [InlineData(Roles.Student, "/bonus-quiz/submit")]
  [InlineData(Roles.Teacher, "/courses/algebra/evaluate/overview")]
  [InlineData(Roles.Admin, "/courses/algebra/build/ai/generateimages")]
  public async Task SubmitChange_ValidRoleWithoutAntiforgeryToken_ReturnsBadRequest(string role, string path)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient(role);
    using var response = await client.PostAsJsonAsync(path, new { }, cancellationToken);
    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal("Invalid anti-forgery token.", await response.Content.ReadFromJsonAsync<string>(cancellationToken));
  }

  [Fact]
  public async Task Impersonate_KnownStudent_SwitchesIdentityUntilLogout()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient(Roles.Admin);
    using var impersonation = await client.GetAsync("/impersonate/student@example.test", cancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, impersonation.StatusCode);
    using var home = await client.GetAsync("/", cancellationToken);
    Assert.Equal("/assignments", home.Headers.Location.OriginalString);
    var page = await client.GetStringAsync("/assignments", cancellationToken);
    var token = AppFactory.AntiforgeryTokenRegex.Match(page).Groups[1].Value;
    Assert.NotEmpty(token);
    using var content = new FormUrlEncodedContent([KeyValuePair.Create("__RequestVerificationToken", token)]);
    using var logout = await client.PostAsync("/logout", content, cancellationToken);
    Assert.Equal(HttpStatusCode.Redirect, logout.StatusCode);
    Assert.Equal("/", logout.Headers.Location.OriginalString);
    using var anonymousHome = await client.GetAsync("/", cancellationToken);
    Assert.Equal("/courses", anonymousHome.Headers.Location.OriginalString);
  }

  [Theory]
  [InlineData("GET", null, HttpStatusCode.MethodNotAllowed)]
  [InlineData("POST", null, HttpStatusCode.BadRequest)]
  [InlineData("POST", "invalid", HttpStatusCode.BadRequest)]
  public async Task Logout_InvalidRequest_LeavesSessionActive(string method, string token, HttpStatusCode expected)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient(Roles.Student);
    await client.GetStringAsync("/assignments", cancellationToken);
    using var request = new HttpRequestMessage(new HttpMethod(method), "/logout");
    if (token is not null)
      request.Content = new FormUrlEncodedContent([KeyValuePair.Create("__RequestVerificationToken", token)]);

    using var response = await client.SendAsync(request, cancellationToken);

    Assert.Equal(expected, response.StatusCode);
    using var home = await client.GetAsync("/", cancellationToken);
    Assert.Equal("/assignments", home.Headers.Location.OriginalString);
  }

  [Fact]
  public async Task Impersonate_UnknownUser_ReturnsNotFound()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient(Roles.Admin);
    using var response = await client.GetAsync("/impersonate/unknown@example.test", cancellationToken);
    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    Assert.Contains("User not found", await response.Content.ReadAsStringAsync(cancellationToken));
  }
}
