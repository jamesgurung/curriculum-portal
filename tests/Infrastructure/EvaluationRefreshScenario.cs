using System.Net;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class EvaluationRefreshScenario : IDisposable
{
  internal static readonly DateTimeOffset SourceDate = new(2024, 1, 1, 0, 0, 0, TimeSpan.Zero);
  private readonly StubHttpHandler usage;
  private readonly AIScenario ai;
  private readonly CourseEvaluationService evaluations;
  public CurriculumScenario Curriculum { get; }
  public int UsageChecks { get; private set; }

  public EvaluationRefreshScenario(CurriculumScenario curriculum, int budget)
  {
    Curriculum = curriculum;
    usage = new(_ =>
    {
      UsageChecks++;
      return new(HttpStatusCode.OK) { Content = new StringContent("""{"data":[]}""") };
    });
    ai = new(courses: curriculum.Courses, tokenLimit: budget, http: usage);
    evaluations = new(curriculum.Courses, ai.AI, ai.Budget, ai.Options, NullLogger<CourseEvaluationService>.Instance);
  }

  public async Task SeedAsync(string id, int generatedDaysAgo, bool unitStale = true, bool overviewStale = false, int stage = 3)
  {
    await Curriculum.AddCourseAsync(id, id, stage);
    var unitId = id + "-unit";
    await Curriculum.Courses.UpdateUnitAsync(new() { PartitionKey = id, RowKey = unitId, EvaluationUpdatedAt = SourceDate });
    await Curriculum.Courses.UploadCourseEvaluationAsync(id, new CourseEvaluation
    {
      Overall = new() { SourceUnitIds = [unitId], EvaluationSourceUpdatedAt = SourceDate,
        Model = overviewStale ? "old-model" : ai.Options.OpenAIModel, GeneratedAt = SourceDate },
      Units = [new(unitId, "Circuits", new(), new()) { EvaluationSourceUpdatedAt = SourceDate,
        Model = unitStale ? "old-model" : ai.Options.OpenAIModel, GeneratedAt = SourceDate.AddDays(-generatedDaysAgo) }]
    });
  }

  public Task RunAsync(CancellationToken cancellationToken) => evaluations.RefreshOutdatedEvaluationsAsync(cancellationToken);

  public void Dispose()
  {
    evaluations.Dispose();
    ai.Dispose();
    usage.Dispose();
  }
}
