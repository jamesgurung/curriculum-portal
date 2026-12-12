using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace CurriculumPortal.Tests.Infrastructure;

public sealed class AuthenticationFixture : IAsyncLifetime
{
  private ServiceProvider _services;
  internal CookieAuthenticationOptions Cookies => _services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get("Cookies");
  internal OpenIdConnectOptions Microsoft => _services.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get("Microsoft");
  internal IServiceProvider Services => _services;

  public async ValueTask InitializeAsync()
  {
    const string header = "Id,Email,FirstName,LastName,Classes\n";
    var options = TestOptions.Create();
    var config = await new TestStorage().LoadConfigAsync(
      teachers: header + "1,admin@example.test,Jo,Lee,8A/Ma\n2,teacher@example.test,Sam,Lee,8A/Ma",
      students: header + "3,student@example.test,Pat,Lee,8A/Ma");
    var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
    builder.Services.AddLogging(TestOutputLoggerProvider.Configure);
    builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
    builder.ConfigureAuth(config, options);
    _services = builder.Services.BuildServiceProvider();
  }

  public ValueTask DisposeAsync() => _services.DisposeAsync();
}
