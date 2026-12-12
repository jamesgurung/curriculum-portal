using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class WeeklyBehaviourScenario : IBehaviourRecordService
{
  public List<(string Group, int Student)> Positive { get; } = [];
  public List<(string Group, int Student)> Negative { get; } = [];

  public async Task RunAsync(int yearGroup, int month, int completed, bool listed, CancellationToken cancellationToken)
  {
    var scenario = await AssignmentScenario.CreateAsync(students: $"""
      Id,Email,FirstName,LastName,Classes,TutorGroup
      17,case@example.test,Case,Student,{yearGroup}X/Ma1,{yearGroup}A
      19,control@example.test,Control,Student,{yearGroup}X/Ma1,{yearGroup}A
      """);
    if (listed) await scenario.Config.TrySetExemptionAsync(17, true, cancellationToken);

    var academicYear = ClassNameParser.GetAcademicYear(AssignmentScenario.DueDate);
    var due = new DateOnly(month >= 8 ? academicYear : academicYear + 1, month, 1);
    due = due.AddDays(((int)DayOfWeek.Monday - (int)due.DayOfWeek + 7) % 7);
    var date = due.ToString("yyyy-MM-dd");
    scenario.Course.KeyStage = yearGroup >= 12 ? 5 : yearGroup >= 10 ? 4 : 3;
    await scenario.Courses.UpdateCourseAsync(scenario.Course, cancellationToken);
    var assignmentKey = $"{yearGroup:D2}_maths";
    await scenario.Storage.AddAssignmentAsync(date, assignmentKey, 100);
    foreach (var (student, count) in new[] { (17, completed), (19, 100) })
    {
      await scenario.Storage.Tables.GetTableClient("submissions").AddEntityAsync(new AssignmentSubmissionEntity
      {
        PartitionKey = date, RowKey = $"{student:D6}_{assignmentKey}", Completed = count, LockedUntil = DateTimeOffset.UnixEpoch
      }, cancellationToken);
    }

    var options = new AppOptions { AssignmentCompletionHighThreshold = 80, AssignmentCompletionLowThreshold = 50 };
    using var automation = new AssignmentAutomationService(scenario.Service, null, scenario.Config, options, null, null,
      this, null, TimeProvider.System, NullLogger<AssignmentAutomationService>.Instance);
    await automation.IssueBehavioursAsync(due, cancellationToken);
  }

  public Task<(int Positive, int Negative)> IssueBehavioursAsync(Dictionary<string, List<User>> positiveStudentsByBehaviour,
    Dictionary<string, List<User>> negativeStudentsByBehaviour)
  {
    Positive.AddRange(positiveStudentsByBehaviour.SelectMany(group => group.Value.Select(student => (group.Key, student.Id))));
    Negative.AddRange(negativeStudentsByBehaviour.SelectMany(group => group.Value.Select(student => (group.Key, student.Id))));
    return Task.FromResult((Positive.Count, Negative.Count));
  }
}
