using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Curriculum;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "Curriculum")]
public class CourseStorageTests
{
  [Fact]
  public async Task ListCourses_MultipleStagesAndLeaders_OrdersCoursesAndResolvesNamedLeaders()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync(teachers: """
      Id,Email,FirstName,LastName,Classes
      1,lead@example.test,Sara,Jones,7A/Sc1
      """);
    await scenario.AddCourseAsync("chemistry", "Chemistry", 4);
    await scenario.AddCourseAsync("science", "Science", leaders: "unknown@example.test,lead@example.test");
    await scenario.AddCourseAsync("art", "Art", leaders: "");

    var courses = await scenario.Courses.ListCoursesAsync(cancellationToken);

    Assert.Equal(["Art", "Science", "Chemistry"], courses.Select(course => course.Name));
    Assert.Equal(["", "Sara Jones", "Sara Jones"], courses.Select(course => course.LeaderNames));
    Assert.Null(await scenario.Courses.TryGetCourseAsync("unlisted", cancellationToken));
  }

  [Fact]
  public async Task ListCourses_NoLeaderAssigned_ReturnsCourseWithEmptyLeaderNames()
  {
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.AddCourseAsync(leaders: null);
    List<CourseEntity> courses = [];

    var error = await Record.ExceptionAsync(async () => { courses = await scenario.Courses.ListCoursesAsync(TestContext.Current.CancellationToken); });

    Assert.Null(error);
    Assert.Equal(string.Empty, Assert.Single(courses).LeaderNames);
  }

  [Fact]
  public async Task ListUnits_CourseFilter_OrdersOnlyMatchingUnitsAndExposesImageSizes()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = "art", RowKey = "other", YearGroup = 7 }, cancellationToken);
    await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "second", YearGroup = 8, HasImage = true }, cancellationToken);
    await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "first", YearGroup = 7 }, cancellationToken);

    var units = await scenario.Courses.ListUnitsAsync("science", cancellationToken);

    Assert.Equal(["first", "second"], units.Select(unit => unit.RowKey));
    Assert.Null(units[0].ImageUrl);
    Assert.Null(units[0].ImageSrcSet);
    Assert.Equal("/images/second.1536.webp", new Uri(units[1].ImageUrl).AbsolutePath);
    Assert.Equal(["384w", "768w", "1536w"], units[1].ImageSrcSet.Split(", ").Select(source => source.Split(' ')[1]));
  }

  [Fact]
  public async Task DeleteUnit_SavedMaterials_RemovesOnlyTargetUnitMaterialsAndImages()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "energy" }, cancellationToken);
    await scenario.Courses.UploadBlobAsync("energy", new KeyKnowledge { DeclarativeKnowledge = ["Energy is conserved."] }, cancellationToken);
    await scenario.Courses.UploadBlobAsync("energy", new Assessment { Sections = [new() { Title = "Application" }] }, cancellationToken);
    await scenario.Courses.UploadBlobAsync("energy", new QuestionBank { Questions = [new() { Question = "Which unit?" }] }, cancellationToken);
    await scenario.Courses.UploadBlobAsync("another", new Assessment { Sections = [new() { Title = "Keep" }] }, cancellationToken);
    var images = scenario.Storage.Blobs.GetBlobContainerClient("images");
    foreach (var width in new[] { 384, 768, 1536 })
      await images.GetBlobClient($"energy.{width}.webp").UploadAsync(BinaryData.FromString("image"), overwrite: true, cancellationToken);
    Assert.Equal("Energy is conserved.", Assert.Single((await scenario.Courses.GetBlobAsync<KeyKnowledge>("energy", cancellationToken)).DeclarativeKnowledge));
    Assert.Equal("Application", Assert.Single((await scenario.Courses.GetBlobAsync<Assessment>("energy", cancellationToken)).Sections).Title);
    Assert.Equal("Which unit?", Assert.Single((await scenario.Courses.GetBlobAsync<QuestionBank>("energy", cancellationToken)).Questions).Question);

    await scenario.Courses.DeleteUnitAsync("science", "energy");

    Assert.Null(await scenario.Courses.TryGetUnitAsync("science", "energy", cancellationToken));
    Assert.Empty((await scenario.Courses.GetBlobAsync<KeyKnowledge>("energy", cancellationToken)).DeclarativeKnowledge);
    Assert.Empty((await scenario.Courses.GetBlobAsync<Assessment>("energy", cancellationToken)).Sections);
    Assert.Empty((await scenario.Courses.GetBlobAsync<QuestionBank>("energy", cancellationToken)).Questions);
    foreach (var width in new[] { 384, 768, 1536 })
      Assert.False((await images.GetBlobClient($"energy.{width}.webp").ExistsAsync(cancellationToken)).Value);
    Assert.Equal("Keep", Assert.Single((await scenario.Courses.GetBlobAsync<Assessment>("another", cancellationToken)).Sections).Title);
  }

  [Theory]
  [InlineData(0)]
  [InlineData(101)]
  public async Task UpdateUnitRationales_OutsideTransactionSize_RejectsBatch(int count)
  {
    var scenario = await CurriculumScenario.CreateAsync();
    var units = Enumerable.Range(0, count).Select(i => new UnitEntity { PartitionKey = "science", RowKey = $"unit-{i}" }).ToList();
    var rationales = units.ToDictionary(unit => unit.RowKey, unit => new UnitRationaleResponse());

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Courses.UpdateUnitRationalesAsync(units, rationales, TestContext.Current.CancellationToken));

    Assert.Equal("The unit rationales could not be updated safely.", error.Message);
  }

  [Fact]
  public async Task UpdateUnitRationales_ChangedAndUnchangedUnits_PreservesMetadataAndInvalidatesOnlyChangedEvaluation()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    var originalTime = DateTimeOffset.UnixEpoch;
    foreach (var id in new[] { "energy", "forces" })
    {
      await scenario.Courses.UpdateUnitAsync(new()
      {
        PartitionKey = "science", RowKey = id, WhyThis = "Existing", WhyNow = "Now", Title = "Keep title", EvaluationUpdatedAt = originalTime
      }, cancellationToken);
    }

    var units = await scenario.Courses.ListUnitsAsync("science", cancellationToken);
    var rationales = units.ToDictionary(unit => unit.RowKey, unit => new UnitRationaleResponse
    {
      WhyThis = unit.RowKey == "forces" ? "Revised" : "Existing", WhyNow = "Now"
    });

    await scenario.Courses.UpdateUnitRationalesAsync(units, rationales, cancellationToken);

    var changed = await scenario.Courses.TryGetUnitAsync("science", "forces", cancellationToken);
    var unchanged = await scenario.Courses.TryGetUnitAsync("science", "energy", cancellationToken);
    Assert.Equal(("Revised", "Now", "Keep title"), (changed.WhyThis, changed.WhyNow, changed.Title));
    Assert.True(changed.EvaluationUpdatedAt > originalTime);
    Assert.Equal(originalTime, unchanged.EvaluationUpdatedAt);
  }

  [Fact]
  public async Task UpdateUnitRationales_OneStaleVersion_LeavesAllRationalesUnchanged()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    foreach (var id in new[] { "energy", "forces" })
      await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = id, WhyThis = "Original" }, cancellationToken);
    var units = await scenario.Courses.ListUnitsAsync("science", cancellationToken);
    await scenario.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "forces", WhyThis = "Teacher edit" }, cancellationToken);
    var rationales = units.ToDictionary(unit => unit.RowKey, unit => new UnitRationaleResponse { WhyThis = "Generated" });

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Courses.UpdateUnitRationalesAsync(units, rationales, cancellationToken));

    Assert.Contains("No changes were made.", error.Message);
    Assert.Equal("Original", (await scenario.Courses.TryGetUnitAsync("science", "energy", cancellationToken)).WhyThis);
    Assert.Equal("Teacher edit", (await scenario.Courses.TryGetUnitAsync("science", "forces", cancellationToken)).WhyThis);
  }
}
