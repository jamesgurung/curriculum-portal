using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class AIScenario : IDisposable
{
  public AppOptions Options { get; }
  public AITokenBudgetService Budget { get; }
  public AIService AI { get; }

  private readonly OpenAIEndpoint.Script script;

  public AIScenario(OpenAIEndpoint.Script endpoint = null, CourseService courses = null,
    int tokenLimit = 0, IHttpClientFactory http = null)
  {
    script = endpoint;
    Options = new AppOptions
    {
      OpenAIModel = "test-model",
      OpenAIApiKey = "test-key",
      OpenAIAdminApiKey = "test-usage-key",
      MicrosoftFoundryEndpoint = endpoint?.Address ?? "http://127.0.0.1:0",
      DailyTokenLimit = tokenLimit
    };
    Budget = new AITokenBudgetService(Options, http);
    AI = new AIService(Options, courses, new CacheService(), Budget, NullLogger<AIService>.Instance, http);
  }

  public void Dispose()
  {
    AI.Dispose();
    Budget.Dispose();
    script?.Dispose();
  }
}
