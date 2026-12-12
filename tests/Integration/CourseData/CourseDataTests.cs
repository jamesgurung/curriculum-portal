using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging.Abstractions;

namespace CurriculumPortal.Tests.Integration.CourseData;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "CourseData")]
public class CourseDataTests
{
  [Fact]
  public async Task Get_MathsTiersAndIrrelevantClasses_ShowsOneColumnPerTopicAndOnlyMatchingClasses()
  {
    var scenario = await CurriculumScenario.CreateAsync(students: """
      Id,Email,FirstName,LastName,TutorGroup,Classes
      7,a@example.test,Amy,Young,10A,"10A/Ma1,10B/Sc2,7A/Ma1"
      8,b@example.test,Bea,Abel,10B,"10A/Ma1,10B/Ma2"
      """);
    await scenario.AddCourseAsync("gcse-mathematics", "GCSE Maths", 4, "Ma");
    foreach (var (id, title, term) in new[]
    {
      ("trig", "Higher - Trigonometry", "Spring"), ("algebra", "Foundation Plus - Algebra", "Autumn"),
      ("algebra-higher", "Higher - Algebra", "Autumn"), ("extra", "Skip", "Invalid")
    })
    {
      await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = "gcse-mathematics", RowKey = id, Title = title, Term = term, YearGroup = 10 }, TestContext.Current.CancellationToken);
    }

    using var assessments = new BromcomAssessmentService(scenario.Storage.Blobs, null, scenario.Config, NullLogger<BromcomAssessmentService>.Instance);
    var page = new CourseDataModel(scenario.Courses, scenario.Config, assessments) { PageContext = CurriculumScenario.PageContext() };

    Assert.IsType<PageResult>(await page.OnGetAsync());

    var course = Assert.Single(Assert.Single(page.Departments).Courses);
    var year = Assert.Single(course.YearGroups);
    Assert.Equal(10, year.Year);
    Assert.Equal(["Algebra", "Trigonometry"], year.Units.Select(unit => unit.Title));
    Assert.Equal(["10A/Ma1", "10B/Ma2"], year.Rows.Select(row => row.Name));
    Assert.All(year.Rows, row => Assert.Equal([CourseDataStatus.Unavailable, CourseDataStatus.Unavailable], row.Cells));
  }

  [Fact]
  public async Task Get_StaffWithoutEditableCourses_ForbidsReport()
  {
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.AddCourseAsync();
    var page = new CourseDataModel(scenario.Courses, scenario.Config, null) { PageContext = CurriculumScenario.PageContext("other@example.test") };

    Assert.IsType<ForbidResult>(await page.OnGetAsync());
    Assert.Empty(page.Departments);
  }
}
