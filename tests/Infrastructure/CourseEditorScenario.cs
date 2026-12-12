using Microsoft.Extensions.DependencyInjection;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class CourseEditorScenario(CourseService courses, string id)
{
  public CourseService Courses { get; } = courses;
  public string CourseId { get; } = id;
  public string UnitId => CourseId + "-unit";
  public string CoursePath => $"/courses/{CourseId}/build";
  public string UnitPath => $"/courses/{CourseId}/{UnitId}/build";

  public static async Task<CourseEditorScenario> CreateAsync(AppFactory portal, string id, string leader = "teacher@example.test")
  {
    var scenario = new CourseEditorScenario(portal.Services.GetRequiredService<CourseService>(), id);
    await scenario.Courses.UpdateCourseAsync(new CourseEntity
    {
      PartitionKey = "course", RowKey = id, Name = "Mathematics", SubjectCode = "Ma", KeyStage = 3, Leaders = leader
    });
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = id, RowKey = scenario.UnitId, Title = "First unit", YearGroup = 7, Term = "Spring"
    });
    return scenario;
  }

  public Task<UnitEntity> ReadUnitAsync() => Courses.TryGetUnitAsync(CourseId, UnitId);
}
