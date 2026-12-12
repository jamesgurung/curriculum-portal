using Microsoft.Extensions.Logging;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class TestOutputLoggerProvider(Func<ITestOutputHelper> browserOutput) : ILoggerProvider
{
  internal static void Configure(ILoggingBuilder logging) => Configure(logging, null);

  internal static void Configure(ILoggingBuilder logging, Func<ITestOutputHelper> browserOutput)
  {
    logging.ClearProviders().AddProvider(new TestOutputLoggerProvider(browserOutput)).SetMinimumLevel(LogLevel.Warning)
      .AddFilter("Microsoft", LogLevel.Error).AddFilter("System", LogLevel.Error);
  }

  public ILogger CreateLogger(string categoryName) => new TestOutputLogger(categoryName, browserOutput);
  public void Dispose() { }

  private sealed class TestOutputLogger(string category, Func<ITestOutputHelper> browserOutput) : ILogger
  {
    public IDisposable BeginScope<TState>(TState state) => null;
    public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.None;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
      Func<TState, Exception, string> formatter)
    {
      if (!IsEnabled(logLevel)) return;
      var output = browserOutput?.Invoke() ?? TestContext.Current.TestOutputHelper;
      if (output is null) return;
      var message = $"{logLevel}: {category}[{eventId.Id}] {formatter(state, exception)}";
      output.WriteLine(exception is null ? message : $"{message}{Environment.NewLine}{exception}");
    }
  }
}
