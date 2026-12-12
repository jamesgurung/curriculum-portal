using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace CurriculumPortal.Tests.Integration.Exemptions;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "Exemptions")]
public class ExemptionsTests
{
  [Fact]
  public async Task Get_DuplicateNamesAndFormerStudents_DisambiguatesLabelsAndKeepsUnenrolledIdsRemovable()
  {
    var scenario = await CurriculumScenario.CreateAsync(exemptions: "UserId\n7\n44", students: """
      Id,Email,FirstName,LastName,TutorGroup,Classes
      7,one@example.test,Jo,Lee,7A,7A/Sc1
      8,two@example.test,Jo,Lee,7A,7A/Sc1
      """);
    var page = new ExemptionsModel(scenario.Config) { PageContext = CurriculumScenario.PageContext(role: Roles.Admin) };

    await page.OnGetAsync();

    Assert.Equal([(7, "Jo Lee (7A) · 7"), (44, "Student ID 44")], page.Exempt);
    Assert.Equal([(8, "Jo Lee (7A) · 8")], page.Available);
    Assert.IsType<RedirectToPageResult>(await page.OnPostRemoveAsync(44));
    Assert.Equal([7], (await scenario.Config.GetExemptionsAsync(TestContext.Current.CancellationToken)).Order());
  }

  [Theory]
  [InlineData(null)]
  [InlineData(999)]
  public async Task Add_InvalidStudent_ShowsValidationAndPreservesExemptions(int? studentId)
  {
    var scenario = await CurriculumScenario.CreateAsync(exemptions: "UserId\n7");
    var page = new ExemptionsModel(scenario.Config) { PageContext = CurriculumScenario.PageContext(role: Roles.Admin) };

    Assert.IsType<PageResult>(await page.OnPostAddAsync(studentId));

    Assert.Equal("Select a valid student.", page.Error);
    Assert.Equal([7], (await scenario.Config.GetExemptionsAsync(TestContext.Current.CancellationToken)).Order());
  }

  [Fact]
  public async Task Add_CurrentStudent_PersistsOnceAcrossRepeatRequests()
  {
    var scenario = await CurriculumScenario.CreateAsync(students: "Id,Email,FirstName,LastName,TutorGroup,Classes\n7,jo@example.test,Jo,Lee,7A,7A/Sc1");
    var page = new ExemptionsModel(scenario.Config) { PageContext = CurriculumScenario.PageContext(role: Roles.Admin) };

    Assert.IsType<RedirectToPageResult>(await page.OnPostAddAsync(7));
    Assert.IsType<RedirectToPageResult>(await page.OnPostAddAsync(7));

    var stored = (await scenario.Config.ReadBlobAsync("exemptions.csv", TestContext.Current.CancellationToken)).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
    Assert.Equal(["UserId", "7"], stored);
  }
}
