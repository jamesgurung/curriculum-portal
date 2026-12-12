using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Configuration;

[Trait("Category", "Integration")]
[Trait("Feature", "Configuration")]
[Trait("Infrastructure", "InProcess")]
public class ConfigServiceTests
{
  private static readonly string[] TeacherClasses = ["8H/Tu", "8X/Ma1"];

  [Fact]
  public async Task LoadAsync_SchoolRosters_NormalisesAndIndexesUsersWithTheirRoles()
  {
    var config = await new TestStorage().LoadConfigAsync(
      teachers: """
        Id,Email,FirstName,LastName,Classes
        1, ADMIN@Example.Test , Zoë , Young ,"8X/Ma1, 8H/Tu,8x/ma1"
        2,art@example.test,Tia,Arch,9A/Ar1
        bad,unknown@example.test,Ted,Stone,9A/Ar1
        3,,Missing,Email,8C/Tu
        """,
      students: """
        Id,Email,FirstName,LastName,Classes,TutorGroup,PupilPremium
        4,Student@Example.Test, Anna , Young ,8X/Ma1, 8H ,true
        """,
      adminEmails: "other@example.test, ADMIN@example.test,student@example.test",
      seniorLeaders: "Email\n Art@Example.Test \nART@example.test");

    Assert.Equal(["art@example.test", "admin@example.test"], config.Teachers.Select(o => o.Email));
    var teacher = config.UsersByEmail["ADMIN@EXAMPLE.TEST"];
    Assert.Equal("Zoë Young", teacher.DisplayName);
    Assert.Equal("8H", teacher.TutorGroup);
    Assert.Equal(TeacherClasses, teacher.Classes);
    Assert.True(teacher.IsAdmin);
    Assert.True(teacher.IsTeacher);
    Assert.False(config.Teachers[0].IsAdmin);
    var student = Assert.Single(config.Students);
    Assert.Same(student, config.UsersByEmail["STUDENT@example.test"]);
    Assert.False(student.IsTeacher);
    Assert.False(student.IsAdmin);
    Assert.True(student.PupilPremium);
    Assert.Equal("8H", student.TutorGroup);
    Assert.Single(config.SeniorLeaders);
    Assert.True(config.SeniorLeaders.Contains("ART@EXAMPLE.TEST"));
  }

  [Fact]
  public async Task LoadAsync_HolidayRanges_SortsValidDatesAndIncludesSingleDays()
  {
    var config = await new TestStorage().LoadConfigAsync(holidays: """
      Start,End
      2025-12-20,2026-01-04
      2025-04-20,2025-04-18
      2025-06-01,n/a
      2025-02-29,2025-03-02
      2025-05-05,2025-05-05
      """);

    Assert.Equal(
    [
      (new DateOnly(2025, 5, 5), new DateOnly(2025, 5, 5)),
      (new DateOnly(2025, 12, 20), new DateOnly(2026, 1, 4))
    ], config.Holidays.Select(o => (o.Start, o.End)));
  }

  [Fact]
  public async Task LoadAsync_Checklist_TrimsNamesAndPreservesOptionalAndRequiredItems()
  {
    var config = await new TestStorage().LoadConfigAsync(checklist: """
      [{"id":" map-v1_A ","title":" Map "},{"id":"quiz","title":"Quiz","required":true}]
      """);

    Assert.Equal([("map-v1_A", "Map", false), ("quiz", "Quiz", true)],
      config.ChecklistItems.Select(o => (o.Id, o.Title, o.Required)));
  }

  [Theory]
  [InlineData("not-json", "invalid")]
  [InlineData("null", "invalid")]
  [InlineData("[null]", "id/title")]
  [InlineData("""[{"id":"map","title":" "}]""", "id/title")]
  [InlineData("""[{"title":"Map"}]""", "id/title")]
  [InlineData("""[{"id":"bad id","title":"Map"}]""", "invalid id")]
  [InlineData("""[{"id":"map","title":"Map"},{"id":" MAP ","title":"Atlas"}]""", "duplicate id")]
  public async Task LoadAsync_InvalidChecklist_RejectsConfiguration(string checklist, string expectedError)
  {
    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => new TestStorage().LoadConfigAsync(checklist: checklist));

    Assert.Contains(expectedError, error.Message, StringComparison.OrdinalIgnoreCase);
  }

  [Fact]
  public async Task LoadAsync_DuplicateRosterEmail_RejectsAmbiguousIdentity()
  {
    const string header = "Id,Email,FirstName,LastName,Classes";
    await Assert.ThrowsAsync<ArgumentException>(() => new TestStorage().LoadConfigAsync(
      teachers: header + "\n1,alex@example.test,Alex,Day,8X/Ma1",
      students: header + "\n2,ALEX@example.test,Alex,Day,8X/Ma1"));
  }

  [Fact]
  public async Task ReloadAsync_InvalidChecklist_PreservesPreviousRostersAndIndex()
  {
    var config = await new TestStorage().LoadConfigAsync();
    var teachers = config.Teachers;
    var students = config.Students;
    var index = config.UsersByEmail;
    await config.UpdateDataFileAsync("teachers.csv", "Id,Email,Classes\n1,teacher@example.test,8A/Ma");
    await config.UpdateDataFileAsync("students.csv", "Id,Email,Classes\n2,student@example.test,8A/Ma");
    await config.UpdateDataFileAsync("checklist.json", "invalid");

    await Assert.ThrowsAsync<InvalidOperationException>(config.ReloadAsync);

    Assert.Same(teachers, config.Teachers);
    Assert.Same(students, config.Students);
    Assert.Same(index, config.UsersByEmail);
  }

  [Fact]
  public async Task ReloadAsync_UpdatedFiles_RefreshesCachedDataAndLogos()
  {
    var config = await new TestStorage().LoadConfigAsync();
    await config.UpdateDataFileAsync("seniorleaders.csv", "Email\nnew@example.test");
    await config.UpdateDataFileAsync("school-logo.png", "new-logo");
    await config.LoadAsync();
    Assert.Empty(config.SeniorLeaders);
    Assert.Equal("logo"u8.ToArray(), config.SchoolLogoBytes);

    await config.ReloadAsync();

    Assert.Equal("new@example.test", Assert.Single(config.SeniorLeaders));
    Assert.Equal("new-logo"u8.ToArray(), config.SchoolLogoBytes);
    Assert.Equal("navbar"u8.ToArray(), config.SchoolNavbarLogoBytes);
  }
}
