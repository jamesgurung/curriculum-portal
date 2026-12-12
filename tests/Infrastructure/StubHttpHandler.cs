using System.Runtime.ExceptionServices;
using Microsoft.Identity.Client;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class StubHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler, IHttpClientFactory, IMsalHttpClientFactory
{
  private ExceptionDispatchInfo failure;
  private HttpClient msal;
  HttpClient IMsalHttpClientFactory.GetHttpClient() => LazyInitializer.EnsureInitialized(ref msal, () => CreateClient("msal"));

  internal void Verify() => Interlocked.Exchange(ref failure, null)?.Throw();

  public HttpClient CreateClient(string name) => new(this, disposeHandler: false);

  protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
  {
    cancellationToken.ThrowIfCancellationRequested();
    try
    {
      return Task.FromResult(respond(request) ?? throw new InvalidOperationException($"Unexpected {request.Method} {request.RequestUri}"));
    }
    catch (Exception error)
    {
      // A provider failure may be caught by the application. Surface a broken script at the test boundary.
      Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
      throw;
    }
  }

  protected override void Dispose(bool disposing)
  {
    base.Dispose(disposing);
    if (!disposing) return;
    msal?.Dispose();
    Verify();
  }
}
