using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CurriculumPortal.Tests.Integration.RecordSheets;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "RecordSheets")]
public class RecordSheetTests
{
  [Fact]
  public async Task Get_ApplicationAndQuizSections_GroupsYearRosterAndTotalsQuizMarks()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync(students: """
      Id,Email,FirstName,LastName,TutorGroup,Classes
      1,a@example.test,Amy,Young,7A,"7A/Sc1,7A/Wa1"
      2,b@example.test,Bea,Abel,7B,7A/Wa1
      3,c@example.test,Cam,Dunn,8A,8A/Wa2
      4,d@example.test,Dan,Hall,7A,7A/Sc1
      """);
    await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "energy", Title = "Energy", YearGroup = 7 }, cancellationToken);
    await scenario.Courses.UploadBlobAsync("energy", new Assessment
    {
      Sections =
      [
        new() { Title = "application", Questions = [new() { Question = "Sketch a circuit", Marks = 5 }, new() { Question = "Explain", Marks = 3 }] },
        new() { Title = "Recall", Questions = [new() { Marks = 2 }, new() { Marks = 3 }] },
        new() { Title = "Review", Questions = [new() { Marks = 4 }] }
      ]
    }, cancellationToken);
    var page = new RecordSheetsModel(scenario.Courses, scenario.Config);

    Assert.IsType<PageResult>(await page.OnGetAsync("science", "energy"));

    Assert.Equal("Energy", page.Data.UnitTitle);
    Assert.Equal([("Sketch a circuit", 5), ("Explain", 3), ("Knowledge Quiz", 9)], page.Data.Elements.Select(e => (e.Title, e.MaxMarks)));
    var group = Assert.Single(page.Data.Classes);
    Assert.Equal("7A/Wa1", group.Name);
    Assert.Equal(["Abel, Bea", "Young, Amy"], group.Students);
  }

  [Theory]
  [InlineData(false, false, "Unit not found.")]
  [InlineData(true, false, "No assessment found for this unit.")]
  [InlineData(true, true, "No 'Application' section found in the assessment.")]
  public async Task Get_IncompleteAssessment_ExplainsWhyRecordSheetIsUnavailable(bool hasUnit, bool hasSection, string expected)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    if (hasUnit)
      await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "energy" }, cancellationToken);
    if (hasSection)
      await scenario.Courses.UploadBlobAsync("energy", new Assessment { Sections = [new() { Title = "Recall" }] }, cancellationToken);
    var page = new RecordSheetsModel(scenario.Courses, scenario.Config);

    var result = await page.OnGetAsync("science", "energy");

    Assert.Equal(expected, Assert.IsType<NotFoundObjectResult>(result).Value);
  }
}
