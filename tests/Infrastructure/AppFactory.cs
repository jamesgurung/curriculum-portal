using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.Testing.Handlers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace CurriculumPortal.Tests.Infrastructure;

public partial class AppFactory : WebApplicationFactory<CoursesModel>, IAsyncLifetime
{
  public const string UnitId = "00000000-0000-0000-0000-000000000001";
  private readonly DirectoryInfo contentRoot = Directory.CreateTempSubdirectory("curriculum-http-");
  private WebApplication bootstrap;
  internal ITestOutputHelper BrowserOutput { get; set; }
  private readonly StubHttpHandler outbound = new(_ => null);
  internal OpenAIEndpoint Ai { get; } = new();
  internal TestStorage Storage { get; } = new();

  public async ValueTask InitializeAsync()
  {
    const string header = "Id,Email,FirstName,LastName,Classes,TutorGroup,PupilPremium";
    var config = await Storage.LoadConfigAsync(
      teachers: header + "\n1,admin@example.test,Al,Admin,,,\n2,teacher@example.test,Jo,Teacher,,,",
      students: header + "\n3,student@example.test,Sam,Student,7A/Ma,7A,false");
    var scenario = new CurriculumScenario(Storage, config);
    await scenario.AddCourseAsync("algebra", "Algebra", subject: "Ma", leaders: "teacher@example.test");
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = "algebra", RowKey = UnitId, Title = "Equations", YearGroup = 7
    });

    // Program reads configuration blobs before its DI container exists.
    // Serve just those blobs over loopback, backed by this fixture's memory store.
    var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions { ContentRootPath = contentRoot.FullName });
    builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
    builder.Services.AddLogging(TestOutputLoggerProvider.Configure);
    builder.Services.AddRouting();
    bootstrap = builder.Build();
    bootstrap.MapGet("/fixture/config/{name}", async (string name) =>
    {
      var content = (await Storage.Blobs.GetBlobContainerClient("config").GetBlobClient(name).DownloadContentAsync()).Value.Content;
      return Results.Bytes(content.ToArray());
    });
    bootstrap.MapPut("/fixture/config/{name}", async (string name, HttpRequest request) =>
    {
      await Storage.Blobs.GetBlobContainerClient("config").GetBlobClient(name).UploadAsync(request.Body, true);
      return Results.StatusCode(StatusCodes.Status201Created);
    });
    await Ai.StartAsync(bootstrap);
    StartServer();
  }

  protected override IHost CreateHost(IHostBuilder builder)
  {
    // Use the real static assets for Razor tag helpers. Configuration is loaded
    // from a separate empty root before the application's startup code executes.
    var manifest = JsonSerializer.Deserialize<Dictionary<string, string>>(
      File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "MvcTestingAppManifest.json")));
    var webRoot = Path.Combine(manifest[typeof(CoursesModel).Assembly.FullName], "wwwroot");
    builder.UseEnvironment("Testing").UseContentRoot(contentRoot.FullName);
    builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(
      new Dictionary<string, string> { [WebHostDefaults.WebRootKey] = webRoot }));
    return base.CreateHost(builder);
  }

  protected override void ConfigureWebApplicationBuilder(IHostApplicationBuilder builder)
  {
    var address = bootstrap.Urls.Single();
    var options = TestOptions.Create();
    options.StorageAccountConnectionString = $"DefaultEndpointsProtocol=http;AccountName=fixture;AccountKey={Convert.ToBase64String(new byte[32])};BlobEndpoint={address}/fixture;TableEndpoint={address}/fixture";
    options.DataProtectionBlobUri = $"{address}/fixture/config/keys?sv=2023-11-03&sr=b&sp=rw&sig=fixture";
    options.MicrosoftFoundryEndpoint = address;
    options.SyncApiKey = "fixture-sync-key";
    options.MicrosoftTenantId = "00000000-0000-0000-0000-000000000001";
    var values = JsonSerializer.SerializeToElement(options).EnumerateObject()
      .ToDictionary(property => property.Name, property => property.Value.ToString());
    values["TEST_CONTENTROOT_CURRICULUMPORTAL"] = contentRoot.FullName;
    values["webOptimizer:enableDiskCache"] = "false";
    builder.Configuration.Sources.Clear();
    builder.Configuration.AddInMemoryCollection(values);
  }

  protected override void ConfigureWebHost(IWebHostBuilder builder)
  {
    builder.UseContentRoot(contentRoot.FullName);
    builder.ConfigureServices(services =>
    {
      services.AddLogging(logging => TestOutputLoggerProvider.Configure(logging, () => BrowserOutput));
      services.Configure<TestServerOptions>(options => options.PreserveExecutionContext = true);
      services.AddDataProtection().UseEphemeralDataProtectionProvider();
      foreach (var service in services.Where(s => s.ServiceType == typeof(IHostedService)
        && (s.ImplementationFactory is not null || s.ImplementationType == typeof(CourseEvaluationAutomationService)
          || s.ImplementationType?.Name == "DataProtectionHostedService")).ToArray())
      {
        services.Remove(service);
      }

      services.AddSingleton<IHttpClientFactory>(outbound);
      services.AddSingleton(sp => TeamsGraph.Create(sp.GetRequiredService<CourseService>(), outbound.CreateClient("graph")));
      services.AddSingleton(MailGraph.CreateService(outbound));
      services.AddSingleton(sp => new ServiceAccountAuthService(sp.GetRequiredService<AppOptions>(), Storage.Blobs)
      {
        HttpClientFactory = outbound
      });
      services.AddSingleton(Storage.Blobs);
      services.AddSingleton(Storage.Tables);
      services.Configure<OpenIdConnectOptions>("Microsoft", options => options.Backchannel = outbound.CreateClient("identity"));
      services.PostConfigure<OpenIdConnectOptions>("Microsoft", options =>
        options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
          new() { AuthorizationEndpoint = "https://identity.example.test/authorize" }));
    });
  }

  public HttpClient NewClient(string role = null, string version = AuthConfig.AuthVersion)
  {
    var jar = new CookieContainer();
    var address = new Uri("https://school.example.test");
    var client = CreateDefaultClient(address, new ProviderCheck(this), new CookieContainerHandler(jar));
    if (role is not null) jar.Add(address, AuthCookie(role, version));
    return client;
  }

  internal void VerifyProviders()
  {
    outbound.Verify();
    Ai.Verify();
  }

  // TestServer can return success even if the application caught an unexpected provider call.
  private sealed class ProviderCheck(AppFactory factory) : DelegatingHandler
  {
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
      var response = await base.SendAsync(request, cancellationToken);
      try
      {
        factory.VerifyProviders();
        return response;
      }
      catch
      {
        response.Dispose();
        throw;
      }
    }
  }

  internal Cookie AuthCookie(string role, string version = AuthConfig.AuthVersion)
  {
    var scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    var cookies = Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
    var email = role.ToLowerInvariant() + "@example.test";
    var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, email), new Claim(ClaimTypes.Role, role)], scheme);
    var user = Services.GetRequiredService<ConfigService>().UsersByEmail.GetValueOrDefault(email);
    identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, user?.DirectoryId ?? "Student:999"));
    if (version is not null) identity.AddClaim(new Claim(ClaimTypes.Version, version));
    var issued = cookies.TimeProvider.GetUtcNow();
    var properties = new AuthenticationProperties { IssuedUtc = issued, ExpiresUtc = issued + cookies.ExpireTimeSpan };
    var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), properties, scheme);
    return new Cookie(cookies.Cookie.Name, cookies.TicketDataFormat.Protect(ticket), "/") { Secure = true, HttpOnly = true };
  }

  public async Task<HttpClient> NewEditorAsync(string role = Roles.Teacher)
  {
    var client = NewClient(role);
    try
    {
      var tokenField = AntiforgeryTokenRegex.Match(await client.GetStringAsync("/courses", TestContext.Current.CancellationToken));
      Assert.True(tokenField.Success, "The staff courses page must supply an anti-forgery token.");
      client.DefaultRequestHeaders.Add("X-CSRF-TOKEN", tokenField.Groups[1].Value);
      return client;
    }
    catch
    {
      client.Dispose();
      throw;
    }
  }

  public override async ValueTask DisposeAsync()
  {
    try { await base.DisposeAsync(); }
    finally
    {
      try { await Ai.DisposeAsync(); }
      finally
      {
        GC.SuppressFinalize(this);
        try { if (contentRoot.Exists) contentRoot.Delete(); }
        finally { outbound.Dispose(); }
      }
    }
  }

  [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*\\bvalue=\"([^\"]+)\"")]
  internal static partial Regex AntiforgeryTokenRegex { get; }
}
