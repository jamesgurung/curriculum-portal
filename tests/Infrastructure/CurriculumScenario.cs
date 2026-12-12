using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class CurriculumScenario(TestStorage storage, ConfigService config)
{
  public TestStorage Storage { get; } = storage;
  public ConfigService Config { get; } = config;
  public CourseService Courses { get; } = new(storage.Blobs, storage.Tables, config);

  public XpService CreateXpService() => new(Storage.Tables, Config, Courses, NullLogger<XpService>.Instance);

  public static async Task<CurriculumScenario> CreateAsync(string students = null, string teachers = null,
    string exemptions = null, string checklist = null, string holidays = null)
  {
    var storage = new TestStorage();
    return new(storage, await storage.LoadConfigAsync(students: students, teachers: teachers, exemptions: exemptions,
      checklist: checklist, holidays: holidays));
  }

  public Task AddCourseAsync(string id = "science", string name = "KS3 Science", int stage = 3,
    string subject = "Sc", string leaders = "lead@example.test") =>
    Courses.UpdateCourseAsync(new CourseEntity
    {
      PartitionKey = "course", RowKey = id, Name = name, KeyStage = stage, SubjectCode = subject, Leaders = leaders
    });

  public Task AddLedgerRowAsync(string date, int answers = 0, int completion = 0, int bonus = 0,
    string studentKey = "000007", string completedKeys = "[]", string state = "") =>
    Storage.Tables.GetTableClient("xpledger").AddEntityAsync(new XpLedgerEntity
    {
      PartitionKey = studentKey, RowKey = date, AnswerPoints = answers, CompletionPoints = completion,
      BonusQuizPoints = bonus, CompletedKeysJson = completedKeys, BonusQuizStateJson = state
    });

  public static PageContext PageContext(string email = "lead@example.test", string role = Roles.Teacher) =>
    new()
    {
      HttpContext = new DefaultHttpContext
      {
        User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, email), new Claim(ClaimTypes.Role, role)], "Test"))
      }
    };
}
