using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Http;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class PageAntiforgery : IAntiforgery
{
  public AntiforgeryTokenSet GetAndStoreTokens(HttpContext httpContext) => new("test-request", "test-cookie", "form", "header");
  public AntiforgeryTokenSet GetTokens(HttpContext httpContext) => GetAndStoreTokens(httpContext);
  public Task<bool> IsRequestValidAsync(HttpContext httpContext) => throw new NotSupportedException();
  public Task ValidateRequestAsync(HttpContext httpContext) => throw new NotSupportedException();
  public void SetCookieTokenAndHeader(HttpContext httpContext) => throw new NotSupportedException();
}
