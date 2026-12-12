using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace CurriculumPortal;

public static class AuthConfig
{
  internal const string AuthVersion = "1";

  public static void ConfigureAuth(this WebApplicationBuilder builder, ConfigService config, AppOptions appOptions)
  {
    ArgumentNullException.ThrowIfNull(builder);
    ArgumentNullException.ThrowIfNull(appOptions);
    builder.Services
      .AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
      .AddCookie(options =>
      {
        options.Cookie.Path = "/";
        options.Cookie.HttpOnly = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.LoginPath = "/login";
        options.LogoutPath = "/logout";
        options.AccessDeniedPath = "/denied";
        options.ExpireTimeSpan = TimeSpan.FromDays(60);
        options.SlidingExpiration = false;
        options.ReturnUrlParameter = "path";
        options.Events = new CookieAuthenticationEvents
        {
          OnRedirectToAccessDenied = context =>
          {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
          },
          OnValidatePrincipal = async context =>
          {
            if (context.Principal?.FindFirstValue(ClaimTypes.Version) != AuthVersion ||
              context.Principal.FindFirstValue(ClaimTypes.NameIdentifier) is not { } id ||
              !config.UsersById.TryGetValue(id, out var user))
            {
              context.RejectPrincipal();
              await context.HttpContext.SignOutAsync();
              return;
            }

            context.ReplacePrincipal(CreatePrincipal(user));
            var now = context.Options.TimeProvider.GetUtcNow();
            if (context.Properties.IssuedUtc is { } issued && now - issued < TimeSpan.FromDays(1)) return;

            if (context.Properties.IssuedUtc is null || context.Properties.ExpiresUtc is null)
            {
              context.Properties.IssuedUtc = now;
              context.Properties.ExpiresUtc = now + context.Options.ExpireTimeSpan;
            }
            context.ShouldRenew = true;
          }
        };
      })
      .AddOpenIdConnect("Microsoft", options =>
      {
        options.Authority = $"https://login.microsoftonline.com/{appOptions.MicrosoftTenantId}/v2.0/";
        options.ClientId = appOptions.MicrosoftClientId;
        options.ClientSecret = appOptions.MicrosoftClientSecret;
        options.ResponseType = OpenIdConnectResponseType.Code;
        options.ResponseMode = OpenIdConnectResponseMode.Query;
        options.MapInboundClaims = false;
        options.Scope.Clear();
        options.Scope.Add("openid");
        options.Scope.Add("profile");
        options.Events = new OpenIdConnectEvents
        {
          OnRedirectToIdentityProvider = context =>
          {
            context.ProtocolMessage.Prompt = "select_account";
            return Task.CompletedTask;
          },
          OnTicketReceived = context =>
          {
            var email = context.Principal.FindFirstValue("upn")?.ToLowerInvariant();
            if (TryCreatePrincipal(email, config, out var principal))
            {
              context.Principal = principal;
              if (principal.IsInRole(Roles.Student) && context.ReturnUri?.StartsWith("/assignments", StringComparison.OrdinalIgnoreCase) != true)
                context.ReturnUri = "/assignments";
            }
            else
            {
              context.Fail("Unauthorised");
              context.Response.Redirect("/denied");
              context.HandleResponse();
            }
            return Task.CompletedTask;
          }
        };
      });

    builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build());
  }

  private static bool TryCreatePrincipal(string email, ConfigService config, out ClaimsPrincipal principal)
  {
    if (email is null || !config.UsersByEmail.TryGetValue(email, out var user))
    {
      principal = null;
      return false;
    }
    principal = CreatePrincipal(user);
    return true;
  }

  private static ClaimsPrincipal CreatePrincipal(User user)
  {
    var identity = new ClaimsIdentity(CookieAuthenticationDefaults.AuthenticationScheme);
    identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, user.DirectoryId));
    identity.AddClaim(new Claim(ClaimTypes.Name, user.Email));
    identity.AddClaim(new Claim(ClaimTypes.GivenName, user.DisplayName));
    identity.AddClaim(new Claim(ClaimTypes.Version, AuthVersion));

    identity.AddClaim(new Claim(ClaimTypes.Role, user.IsTeacher ? Roles.Teacher : Roles.Student));
    if (user.IsAdmin) identity.AddClaim(new Claim(ClaimTypes.Role, Roles.Admin));

    return new ClaimsPrincipal(identity);
  }

  private static readonly string[] authenticationSchemes = ["Microsoft"];

  public static void MapAuthPaths(this WebApplication app)
  {
    app.MapGet("/", [AllowAnonymous] (HttpContext context) =>
    {
      var destination = context.User.Identity?.IsAuthenticated == true && context.User.IsInRole(Roles.Student)
        ? "/assignments"
        : "/courses";

      return Results.Redirect(destination);
    });

    app.MapGet("/login", [AllowAnonymous] (HttpRequest request, [FromQuery] string path = null) =>
    {
      var redirectUri = RedirectHttpResult.IsLocalUrl(path) ? path : request.PathBase.Add("/").Value;
      if (redirectUri.StartsWith("~/", StringComparison.Ordinal))
        redirectUri = request.PathBase.Value + redirectUri[1..];
      var authProperties = new AuthenticationProperties
      {
        RedirectUri = redirectUri,
        AllowRefresh = true,
        IsPersistent = true
      };
      return Results.Challenge(authProperties, authenticationSchemes);
    });

#if DEBUG
    app.MapGet("/debug/signin", [AllowAnonymous] async (HttpContext context, AppOptions options, ConfigService config) =>
    {
      if (!TryCreatePrincipal(options.AdminEmailAddresses[0], config, out var principal))
      {
        return Results.NotFound("User not found.");
      }

      await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
      return Results.Redirect("/");
    });

    app.MapGet("/debug/signinstudent", [AllowAnonymous] async (HttpContext context, ConfigService config) =>
    {
      var student = config.Students.FirstOrDefault(o => ClassNameParser.GetLeadingNumber(o.TutorGroup) == 8);
      if (student is null || !TryCreatePrincipal(student.Email, config, out var principal))
        return Results.NotFound("Year 8 student not found.");

      await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
      return Results.Redirect("/");
    });
#endif

    app.MapGet("/impersonate/{email}", [Authorize(Roles = Roles.Admin)] async (HttpContext context, string email, ConfigService config) =>
    {
      if (!TryCreatePrincipal(email?.Trim().ToLowerInvariant(), config, out var principal))
      {
        return Results.NotFound("User not found.");
      }

      await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal);
      return Results.Redirect("/");
    });

    app.MapPost("/logout", [Authorize] async (HttpContext context, IAntiforgery antiforgery) =>
    {
      var csrfError = await Api.ValidateAntiForgeryAsync(context, antiforgery);
      if (csrfError is not null) return csrfError;

      await context.SignOutAsync();
      return Results.Redirect("/");
    });
  }
}
