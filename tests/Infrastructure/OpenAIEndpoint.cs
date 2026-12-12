using System.Net;
using System.Runtime.ExceptionServices;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace CurriculumPortal.Tests.Infrastructure;

// One loopback server per test class. xUnit runs the rows in a class sequentially,
// but a single generation operation may issue several requests concurrently.
public sealed class OpenAIEndpoint : IAsyncLifetime
{
  private WebApplication server;
  private Script current;
  private ExceptionDispatchInfo failure;

  public async ValueTask InitializeAsync()
  {
    var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
    builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
    builder.Services.AddLogging(TestOutputLoggerProvider.Configure);
    builder.Services.AddRouting();
    await StartAsync(builder.Build());
  }

  internal async Task StartAsync(WebApplication app)
  {
    server = app;
    app.MapPost("/openai/v1/responses", async (JsonElement request) =>
    {
      try
      {
        var script = Volatile.Read(ref current) ?? throw new InvalidOperationException("Unexpected AI request.");
        var output = await script.ReplyAsync(request);
        return Results.Json(new
        {
          id = "resp_test", @object = "response", status = "completed", model = "test-model", created_at = 1800000000,
          output = new[] { new { id = "msg_test", type = "message", role = "assistant", status = "completed",
            content = new[] { new { type = "output_text", text = output, annotations = Array.Empty<object>() } } } }
        });
      }
      catch (Exception error)
      {
        Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
        return Results.BadRequest("Unexpected AI request.");
      }
    });
    app.MapFallback("/{**path}", (HttpRequest request, string path) =>
    {
      var error = new InvalidOperationException($"Unexpected {request.Method} /{path}");
      Interlocked.CompareExchange(ref failure, ExceptionDispatchInfo.Capture(error), null);
      return Results.NotFound();
    });
    await app.StartAsync();
  }

  internal Script Expect(int calls, Func<JsonElement, string> respond) => RespondWith(input => Task.FromResult(respond(input)), calls);

  internal Script RespondWith(string output, int calls = 1) => RespondWith(_ => Task.FromResult(output), calls);

  internal Script RespondWith(Func<JsonElement, Task<string>> respond, int calls = 1)
  {
    var script = new Script(this, respond, calls);
    if (Interlocked.CompareExchange(ref current, script, null) != null)
      throw new InvalidOperationException("Previous AI script is still active.");
    return script;
  }

  internal sealed class Script(OpenAIEndpoint owner, Func<JsonElement, Task<string>> respond, int calls) : IDisposable
  {
    private int received;
    internal string Address => owner.server.Urls.Single();

    internal async Task<string> ReplyAsync(JsonElement request)
    {
      Assert.InRange(Interlocked.Increment(ref received), 1, calls);
      return await respond(request) ?? throw new InvalidOperationException("Unexpected AI schema.");
    }

    public void Dispose()
    {
      if (Interlocked.CompareExchange(ref owner.current, null, this) != this) return;
      owner.Verify();
      Assert.Equal(calls, received);
    }
  }

  internal void Verify() => Interlocked.Exchange(ref failure, null)?.Throw();

  public async ValueTask DisposeAsync()
  {
    if (server != null) await server.DisposeAsync();
    Verify();
    Assert.Null(current);
  }
}
