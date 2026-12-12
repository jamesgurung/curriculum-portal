using System.Security.Claims;
using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Time.Testing;

namespace CurriculumPortal.Tests.Integration.Authentication;

[Trait("Category", "Integration")]
[Trait("Feature", "Authentication")]
[Trait("Infrastructure", "InProcess")]
public class PrincipalTests(AuthenticationFixture fixture) : IClassFixture<AuthenticationFixture>
{
  [Theory]
  [InlineData("ADMIN@example.test", "Teacher:1", Roles.Teacher, true, "/courses", "/courses")]
  [InlineData("teacher@example.test", "Teacher:2", Roles.Teacher, false, "/", "/")]
  [InlineData("student@example.test", "Student:3", Roles.Student, false, "/", "/assignments")]
  [InlineData("student@example.test", "Student:3", Roles.Student, false, "/assignments/42", "/assignments/42")]
  public async Task ReceiveTicket_RegisteredUser_SetsDirectoryRolesAndDestination(
    string email, string id, string expectedRole, bool admin, string returnUri, string destination)
  {
    var context = MakeTicket(email, returnUri);

    await fixture.Microsoft.Events.TicketReceived(context);

    Assert.Equal(email.ToLowerInvariant(), context.Principal.Identity.Name);
    Assert.Equal(id, context.Principal.FindFirstValue(ClaimTypes.NameIdentifier));
    Assert.Equal(AuthConfig.AuthVersion, context.Principal.FindFirstValue(ClaimTypes.Version));
    Assert.True(context.Principal.IsInRole(expectedRole));
    Assert.Equal(admin, context.Principal.IsInRole(Roles.Admin));
    Assert.EndsWith(" Lee", context.Principal.GetDisplayName());
    Assert.Equal(destination, context.ReturnUri);
  }

  [Theory]
  [InlineData("unknown@example.test")]
  [InlineData(null)]
  public async Task ReceiveTicket_UnrecognisedIdentity_RedirectsToDenied(string email)
  {
    var context = MakeTicket(email, "/");

    await fixture.Microsoft.Events.TicketReceived(context);

    Assert.True(context.Result.Handled);
    Assert.Equal(StatusCodes.Status302Found, context.Response.StatusCode);
    Assert.Equal("/denied", context.Response.Headers.Location.ToString());
  }

  [Theory]
  [InlineData("teacher@example.test", false, 0, false)]
  [InlineData("admin@example.test", true, 86399, false)]
  [InlineData("teacher@example.test", false, 86400, true)]
  [InlineData("admin@example.test", true, 86401, true)]
  [InlineData("admin@example.test", true, null, true)]
  public async Task ValidateCookie_StaleDirectoryClaims_AppliesChangesImmediatelyAndRenewsDaily(
    string email, bool admin, int? ageSeconds, bool renew)
  {
    var clock = new FakeTimeProvider();
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "old@example.test"), new Claim(ClaimTypes.Role, Roles.Student),
      new Claim(ClaimTypes.NameIdentifier, admin ? "Teacher:1" : "Teacher:2"),
      new Claim(ClaimTypes.Version, AuthConfig.AuthVersion)], "Cookies");
    if (!admin) identity.AddClaim(new Claim(ClaimTypes.Role, Roles.Admin));
    var properties = new AuthenticationProperties
    {
      IssuedUtc = ageSeconds.HasValue ? clock.GetUtcNow().AddSeconds(-ageSeconds.Value) : null
    };
    var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), properties, "Cookies");
    var context = new CookieValidatePrincipalContext(new DefaultHttpContext { RequestServices = fixture.Services },
      new AuthenticationScheme("Cookies", null, typeof(CookieAuthenticationHandler)),
      new CookieAuthenticationOptions { TimeProvider = clock, ExpireTimeSpan = fixture.Cookies.ExpireTimeSpan }, ticket);

    await fixture.Cookies.Events.ValidatePrincipal(context);

    Assert.Equal(renew, context.ShouldRenew);
    Assert.Equal(email, context.Principal.Identity.Name);
    Assert.Equal(AuthConfig.AuthVersion, context.Principal.FindFirstValue(ClaimTypes.Version));
    Assert.EndsWith(" Lee", context.Principal.GetDisplayName());
    Assert.True(context.Principal.IsInRole(Roles.Teacher));
    Assert.False(context.Principal.IsInRole(Roles.Student));
    Assert.Equal(admin, context.Principal.IsInRole(Roles.Admin));
  }

  private TicketReceivedContext MakeTicket(string email, string returnUri)
  {
    var identity = new ClaimsIdentity("Microsoft");
    if (email is not null) identity.AddClaim(new Claim("upn", email));
    return new TicketReceivedContext(new DefaultHttpContext { RequestServices = fixture.Services },
      new AuthenticationScheme("Microsoft", null, typeof(OpenIdConnectHandler)), fixture.Microsoft,
      new AuthenticationTicket(new ClaimsPrincipal(identity), "Microsoft")) { ReturnUri = returnUri };
  }
}
