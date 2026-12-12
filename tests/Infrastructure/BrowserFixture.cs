using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Playwright;

[assembly: AssemblyFixture(typeof(CurriculumPortal.Tests.Infrastructure.BrowserFixture))]

namespace CurriculumPortal.Tests.Infrastructure;

public sealed class BrowserAppFactory : AppFactory
{
  private readonly X509Certificate2 certificate;
  private string unexpectedBrowserRequest;

  internal void RecordUnexpectedRequest(string url) => Interlocked.CompareExchange(ref unexpectedBrowserRequest, url, null);

  public BrowserAppFactory()
  {
    using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256);
    var now = DateTimeOffset.UtcNow;
    using var generated = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
    certificate = X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pfx), null);
    UseKestrel(options => options.Listen(IPAddress.Loopback, 0, endpoint => endpoint.UseHttps(certificate)));
  }

  internal void EndCase()
  {
    BrowserOutput = null;
    Assert.Multiple(VerifyProviders, () => Assert.Null(Interlocked.Exchange(ref unexpectedBrowserRequest, null)));
  }

  public override async ValueTask DisposeAsync()
  {
    try { await base.DisposeAsync(); }
    finally { certificate.Dispose(); }
  }
}

public sealed class BrowserFixture : IAsyncDisposable
{
  private IPlaywright playwright;
  private readonly Lazy<Task<IBrowser>> browser;

  public BrowserFixture()
  {
    browser = new(async () =>
    {
      playwright = await Playwright.CreateAsync();
      // A closed proxy also blocks external redirect targets, which bypass Playwright routing.
      return await playwright.Chromium.LaunchAsync(new()
      {
        Proxy = new() { Server = "http://127.0.0.1:1", Bypass = "127.0.0.1" }
      });
    });
  }

  public async Task<IBrowserContext> OpenContextAsync(BrowserAppFactory app, string role = null, bool javaScriptEnabled = true)
  {
    // Each test class owns a host. Kestrel doesn't inherit xUnit's execution context.
    app.BrowserOutput = TestContext.Current.TestOutputHelper;
    var address = app.ClientOptions.BaseAddress;
    var context = await (await browser.Value).NewContextAsync(new()
    {
      BaseURL = address.AbsoluteUri,
      IgnoreHTTPSErrors = true,
      JavaScriptEnabled = javaScriptEnabled,
      ServiceWorkers = ServiceWorkerPolicy.Block
    });
    try
    {
      await context.RouteAsync(url => !address.IsBaseOf(new Uri(url)), async route =>
      {
        app.RecordUnexpectedRequest(route.Request.Url);
        await route.AbortAsync();
      });
      var socketBase = new UriBuilder(address) { Scheme = "wss" }.Uri;
      await context.RouteWebSocketAsync(url => !socketBase.IsBaseOf(new Uri(url)), async socket =>
      {
        app.RecordUnexpectedRequest(socket.Url);
        await socket.CloseAsync();
      });
      await context.RouteAsync("https://fonts.googleapis.com/css2?*", route =>
        route.FulfillAsync(new() { ContentType = "text/css", Body = "" }));
      if (role is not null)
      {
        var cookie = app.AuthCookie(role);
        await context.AddCookiesAsync([new()
        {
          Name = cookie.Name, Value = cookie.Value, Url = address.AbsoluteUri,
          Secure = cookie.Secure, HttpOnly = cookie.HttpOnly
        }]);
      }
      return context;
    }
    catch
    {
      await context.DisposeAsync();
      throw;
    }
  }

  public async ValueTask DisposeAsync()
  {
    try
    {
      if (browser.IsValueCreated && browser.Value.IsCompletedSuccessfully)
        await (await browser.Value).CloseAsync();
    }
    finally { playwright?.Dispose(); }
  }
}
