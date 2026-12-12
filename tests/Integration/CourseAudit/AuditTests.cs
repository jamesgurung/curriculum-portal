using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CurriculumPortal.Tests.Integration.CourseAudit;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "CourseAudit")]
public class AuditTests
{
  [Fact]
  public async Task Get_LeaderWithKs3Evaluation_ShowsOnlyOwnedCoursesAndFlagsOutstandingPriorityActions()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync(
      teachers: "Id,Email,FirstName,LastName,Classes\n1,lead@example.test,Alex,Leader,7A/Sc1",
      checklist: """[{"id":"vocab","title":"Vocabulary","required":true},{"id":"reading","title":"Reading","required":false}]""");
    await scenario.AddCourseAsync();
    await scenario.AddCourseAsync("art", "KS3 Art", leaders: "other@example.test");
    await scenario.Courses.UpdateUnitAsync(new()
    {
      PartitionKey = "science", RowKey = "energy", Title = "Energy", YearGroup = 7, Term = "Autumn", WhyThis = "What", WhyNow = "When",
      AssessmentStatus = 2, KeyKnowledgeStatus = 2, Checklist = "vocab,2;reading,0"
    }, cancellationToken);
    await scenario.Courses.UploadCourseEvaluationAsync("science", new()
    {
      Overall = new() { SequencingRecommendedActions = [new() { Priority = 1, Action = "Move the recap" }] },
      Units = [new("energy", "Energy", new() { RecommendedActions = [new() { Priority = 2, Action = "Review wording" }] }, new())]
    }, cancellationToken);
    var page = new AuditModel(scenario.Courses, scenario.Config) { PageContext = CurriculumScenario.PageContext() };

    Assert.IsType<PageResult>(await page.OnGetAsync());

    var department = Assert.Single(page.Departments);
    Assert.Equal("Alex Leader", department.Name);
    var course = Assert.Single(department.Courses);
    Assert.Equal("KS3 Science", course.Name);
    var sequence = Assert.Single(course.Rows, row => row.Name == "Sequencing");
    Assert.Equal((false, 1), (sequence.Cells[^1].Complete, sequence.Cells[^1].Count));
    var unit = Assert.Single(course.Rows, row => row.Name == "Year 7 – Energy");
    var cells = course.Criteria.Zip(unit.Cells).ToDictionary(pair => pair.First.Name, pair => pair.Second);
    Assert.True(cells["Term, why this, and why now"].Complete);
    Assert.False(cells["Linked scheme of work"].Complete);
    Assert.True(cells["Assessment and mark scheme"].Complete);
    Assert.True(cells["Key knowledge defined"].Complete);
    Assert.False(cells["Linked Bromcom data entry column"].Complete);
    Assert.True(cells["Vocabulary"].Complete);
    Assert.Equal((false, false), (cells["Reading"].Complete, cells["Reading"].Important));
    Assert.True(cells["Priority AI feedback addressed"].Complete);
  }

  [Fact]
  public async Task Get_TeacherWithoutEditableCourses_ForbidsAudit()
  {
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.AddCourseAsync();
    var page = new AuditModel(scenario.Courses, scenario.Config) { PageContext = CurriculumScenario.PageContext("other@example.test") };

    Assert.IsType<ForbidResult>(await page.OnGetAsync());
    Assert.Empty(page.Departments);
  }
}
