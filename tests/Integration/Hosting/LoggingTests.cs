using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CurriculumPortal.Tests.Integration.Hosting;

[Collection<ReadOnlyPortal>]
[Trait("Category", "Integration")]
[Trait("Feature", "Hosting")]
public sealed class LoggingTests(AppFactory host)
{
  [Theory]
  [InlineData(1)]
  [InlineData(2)]
  public void SharedHost_LogsOnlyDiagnosticsForCurrentTest(int caseId)
  {
    var output = TestContext.Current.TestOutputHelper;
    Assert.IsType<TestOutputLoggerProvider>(Assert.Single(host.Services.GetServices<ILoggerProvider>()));
    Assert.True(host.Services.GetRequiredService<IOptions<TestServerOptions>>().Value.PreserveExecutionContext);
    var factory = host.Services.GetRequiredService<ILoggerFactory>();
    var application = factory.CreateLogger("Application");
    var framework = factory.CreateLogger("Microsoft.Probe");
    var exception = new InvalidOperationException("Synthetic failure");

    application.LogInformation("Routine application event");
    framework.LogWarning("Routine framework warning");
    application.LogWarning(new EventId(42), "Warning for case {CaseId}", caseId);
    framework.LogError(exception, "Framework error");

    Assert.Contains($"Warning: Application[42] Warning for case {caseId}", output.Output);
    Assert.Contains("Error: Microsoft.Probe[0] Framework error", output.Output);
    Assert.Contains(exception.ToString(), output.Output);
    Assert.DoesNotContain("Routine", output.Output);
  }
}
