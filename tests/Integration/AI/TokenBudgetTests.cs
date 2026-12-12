using System.Net;
using System.Text.Json;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.AI;

[Trait("Category", "Integration")]
[Trait("Feature", "AI")]
public class TokenBudgetTests(OpenAIEndpoint endpoint) : IClassFixture<OpenAIEndpoint>
{
  private const string Usage = """
    {"data":[{"results":[{"input_tokens":10,"output_tokens":20},{"input_tokens":20,"output_tokens":30}]},
      {"results":[{"input_tokens":10,"output_tokens":10}]}]}
    """;

  private static HttpResponseMessage ReadUsage(HttpRequestMessage request)
  {
    Assert.Equal(HttpMethod.Get, request.Method);
    Assert.Equal("/v1/organization/usage/completions", request.RequestUri.AbsolutePath);
    Assert.Equal("Bearer test-usage-key", request.Headers.Authorization.ToString());
    return new(HttpStatusCode.OK) { Content = new StringContent(Usage) };
  }

  [Theory]
  [InlineData(16100, true)]
  [InlineData(16099, false)]
  public async Task ImportTextAssessment_DailyBudgetBoundary_EnforcesLimitAfterSummingAllUsage(int limit, bool allowed)
  {
    using var usage = new StubHttpHandler(ReadUsage);
    using var scenario = new AIScenario(endpoint.RespondWith("""{"sections":[]}""", calls: allowed ? 1 : 0), tokenLimit: limit, http: usage);
    var cancellation = TestContext.Current.CancellationToken;
    if (allowed)
      Assert.Empty((await scenario.AI.ImportTextAssessmentAsync("Empty assessment", cancellation)).Sections);
    else
      await Assert.ThrowsAsync<InsufficientTokensException>(() => scenario.AI.ImportTextAssessmentAsync("Empty assessment", cancellation));
  }

  [Fact]
  public async Task ImportTextAssessment_ConcurrentReservation_RefusesOverspendAndReleasesAfterProviderFailure()
  {
    using var usage = new StubHttpHandler(ReadUsage);
    var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    var script = endpoint.RespondWith(async _ =>
    {
      if (Interlocked.Increment(ref calls) == 1)
      {
        entered.SetResult();
        await release.Task;
        return "invalid json";
      }
      return """{"sections":[]}""";
    }, calls: 2);
    using var scenario = new AIScenario(script, tokenLimit: 16100, http: usage);
    var cancellation = TestContext.Current.CancellationToken;
    var first = scenario.AI.ImportTextAssessmentAsync("First assessment", cancellation);
    try
    {
      await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
      await Assert.ThrowsAsync<InsufficientTokensException>(() => scenario.AI.ImportTextAssessmentAsync("Second assessment", cancellation));
    }
    finally
    {
      release.TrySetResult();
    }
    await Assert.ThrowsAsync<JsonException>(() => first);
    Assert.Empty((await scenario.AI.ImportTextAssessmentAsync("Retry", cancellation)).Sections);
  }
}
