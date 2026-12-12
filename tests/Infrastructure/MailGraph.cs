using System.Net;
using System.Text.Json;
using Microsoft.Graph.Beta;
using Microsoft.Kiota.Abstractions.Authentication;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class MailGraph : IDisposable
{
  private readonly StubHttpHandler handler;
  public List<JsonElement> Messages { get; } = [];
  public MailService Mail { get; }

  public MailGraph(HttpStatusCode status = HttpStatusCode.Accepted)
  {
    handler = new StubHttpHandler(request =>
    {
      Assert.Equal(HttpMethod.Post, request.Method);
      Assert.Equal("/beta/me/sendMail", request.RequestUri.AbsolutePath);
      using var stream = request.Content.ReadAsStream();
      Messages.Add(JsonSerializer.Deserialize<JsonElement>(stream).GetProperty("Message"));
      return new(status);
    });
    Mail = CreateService(handler);
  }

  internal static MailService CreateService(StubHttpHandler transport) => new(null)
  {
    CreateClient = () => new GraphServiceClient(transport.CreateClient("graph"),
      new AnonymousAuthenticationProvider(), "https://graph.example.test/beta")
  };

  public void Dispose() => handler.Dispose();
}
