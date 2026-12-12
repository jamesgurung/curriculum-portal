using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class AssignmentScenario
{
  public static readonly DateOnly DueDate = new(2025, 3, 10);
  public const string ClassName = "8X/Ma1";
  public const string DueDateKey = "2025-03-10";
  public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2025, 3, 10, 8, 5, 0, TimeSpan.Zero));
  public TestStorage Storage { get; } = new();
  public ConfigService Config { get; private set; }
  public AssignmentService Service { get; private set; }
  public CourseService Courses { get; private set; }
  public CourseEntity Course { get; } = new()
  {
    PartitionKey = "course", RowKey = "maths", KeyStage = 3, Name = "Mathematics",
    SubjectCode = "Ma", Leaders = "", AssignmentLength = 2
  };
  public User Student { get; } = new() { Id = 12, Classes = [ClassName] };

  public static async Task<AssignmentScenario> CreateAsync(string teachers = null, string students = null, string holidays = null)
  {
    var scenario = new AssignmentScenario();
    var storage = scenario.Storage;
    scenario.Config = await storage.LoadConfigAsync(teachers: teachers, students: students, holidays: holidays);
    scenario.Courses = new CourseService(storage.Blobs, storage.Tables, scenario.Config);
    var xp = new XpService(storage.Tables, scenario.Config, scenario.Courses, NullLogger<XpService>.Instance);
    var bonus = new BonusQuizService(storage.Tables, scenario.Courses, xp);
    scenario.Service = new AssignmentService(storage.Blobs, storage.Tables, scenario.Config, scenario.Courses, xp, bonus, scenario.Clock,
      NullLogger<AssignmentService>.Instance);
    return scenario;
  }

  public Task AddAssignmentAsync(int questionCount = 2) => Storage.AddAssignmentAsync(DueDateKey, "08_maths", questionCount);

  public Task AddSubmissionAsync(string progress, int completed = 0, bool locked = false) =>
    Storage.Tables.GetTableClient("submissions").AddEntityAsync(new AssignmentSubmissionEntity
    {
      PartitionKey = DueDateKey, RowKey = "000012_08_maths", ClassName = ClassName,
      Progress = progress, Completed = completed,
      LockedUntil = locked ? DateTimeOffset.MaxValue : DateTimeOffset.UnixEpoch
    });

  public Task<AssignmentDetailPageData> DetailAsync() =>
    Service.GetStudentAssignmentDetailAsync(Student, Course, 8, DueDate, ClassName);

  public Task<AssignmentAnswerResponse> AnswerAsync(int question, int answer) =>
    Service.SubmitStudentAssignmentAnswerAsync(Student, Course, 8, DueDate, ClassName,
      new AssignmentAnswerRequest { QuestionNumber = question, Answer = answer });
}
