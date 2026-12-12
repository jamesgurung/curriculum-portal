using CurriculumPortal.Tests.Infrastructure;
using Microsoft.AspNetCore.Mvc;

namespace CurriculumPortal.Tests.Unit.CompletionEmails;

[Trait("Category", "Unit")]
[Trait("Feature", "CompletionEmails")]
public class EmailTemplateTests
{
  [Theory]
  [InlineData(0, 0, 0, 0, 0)]
  [InlineData(1, 1, 0, 3, 25)]
  [InlineData(1, 3, 1, 3, 33)]
  [InlineData(3, 3, 1, 1, 100)]
  public void GetTeacherCompletionTitle_ClassTotals_ReportsWeightedPercentage(int firstDone, int firstTotal, int secondDone, int secondTotal, int percent)
  {
    var report = new TeacherCompletionReport
    {
      Classes =
      [
        new() { CompletedQuestions = firstDone, TotalQuestions = firstTotal },
        new() { CompletedQuestions = secondDone, TotalQuestions = secondTotal }
      ]
    };

    Assert.Equal($"Your Classes Completed {percent}% of Quizzes", EmailTemplateService.GetTeacherCompletionTitle(report));
  }

  [Fact]
  public async Task BuildTutorCompletionEmail_TiedPercentages_OrdersStudentsBySurnameThenFirstName()
  {
    var renderer = new RecordingRazorRenderer();
    var service = new EmailTemplateService(new() { Website = "https://school.example.test/portal/" }, renderer);
    var report = new TutorCompletionReport
    {
      TutorGroup = "10Q",
      CompletionPercentage = 75,
      TutorGroups = [new() { TutorGroup = "10Q", Rank = 2 }],
      Students =
      [
        new() { FirstName = "Dee", LastName = "Brown", CompletionPercentage = 50 },
        new() { FirstName = "Cal", LastName = "Young", CompletionPercentage = 75 },
        new() { FirstName = "Bo", LastName = "Adams", CompletionPercentage = 50 },
        new() { FirstName = "Ada", LastName = "Adams", CompletionPercentage = 50 }
      ]
    };

    var html = await service.BuildTutorCompletionEmailAsync(new ActionContext(), report);

    Assert.Equal("rendered completion email", html);
    Assert.Equal("/Pages/Emails/CompletionEmail.cshtml", renderer.ViewPath);
    Assert.Equal("10Q Completed 75% of Quizzes", renderer.Model.Title);
    Assert.Equal("Year 10 Leaderboard", renderer.Model.LeaderboardTitle);
    Assert.Equal(2, Assert.Single(renderer.Model.TutorGroups).Rank);
    Assert.Equal("https://school.example.test/portal/assignments", renderer.Model.AssignmentsUrl);
    Assert.Equal(["Cal", "Ada", "Bo", "Dee"], Assert.Single(renderer.Model.Sections).Students.Select(row => row.FirstName));
  }

  [Fact]
  public async Task BuildTeacherCompletionEmail_ClassesWithTiedPercentages_OrdersOverviewAndSectionsConsistently()
  {
    var renderer = new RecordingRazorRenderer();
    var service = new EmailTemplateService(new() { Website = "https://school.example.test" }, renderer);
    var report = new TeacherCompletionReport
    {
      Classes =
      [
        new() { ClassName = "7C", CompletionPercentage = 20 },
        new() { ClassName = "8B", CompletionPercentage = 60 },
        new() { ClassName = "8A", CompletionPercentage = 60, Students = [new() { FirstName = "Jay" }] }
      ]
    };

    await service.BuildTeacherCompletionEmailAsync(new ActionContext(), report);

    Assert.Equal(["8A", "8B", "7C"], renderer.Model.ClassOverview.Select(row => row.ClassName));
    Assert.Equal(["8A – 60%", "8B – 60%", "7C – 20%"], renderer.Model.Sections.Select(section => section.Title));
    Assert.Equal("Jay", Assert.Single(renderer.Model.Sections[0].Students).FirstName);
  }
}
