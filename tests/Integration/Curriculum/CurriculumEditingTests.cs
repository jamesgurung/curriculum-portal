using System.Net;
using System.Text.Json;
using Azure.Data.Tables;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Curriculum;

[Trait("Category", "Integration")]
[Trait("Feature", "Curriculum")]
public class CurriculumEditingTests(AppFactory portal) : IClassFixture<AppFactory>
{
  [Theory]
  [InlineData(7)]
  [InlineData(13)]
  public async Task CreateUnit_ValidYear_AllowsSortingAndDeletion(int year)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"create-{year}");
    using var editor = await portal.NewEditorAsync();
    using var create = await editor.PostAsJsonAsync(scenario.CoursePath, new { Title = " Geometry ", YearGroup = year }, cancellationToken);
    Assert.Equal(HttpStatusCode.OK, create.StatusCode);
    var unit = await create.Content.ReadFromJsonAsync<UnitEntity>(cancellationToken);
    Assert.True(Guid.TryParse(unit.RowKey, out _));
    Assert.Equal(("Geometry", year), (unit.Title, unit.YearGroup));

    using var sort = await editor.PutAsJsonAsync(scenario.CoursePath + "/sort-units", new { Order = new[] { unit.RowKey, scenario.UnitId } }, cancellationToken);
    Assert.Equal(HttpStatusCode.NoContent, sort.StatusCode);
    Assert.Equal(1, (await scenario.ReadUnitAsync()).Order);
    Assert.Equal(0, (await scenario.Courses.TryGetUnitAsync(scenario.CourseId, unit.RowKey, cancellationToken)).Order);
    using var delete = await editor.DeleteAsync($"/courses/{scenario.CourseId}/{unit.RowKey}/build", cancellationToken);
    Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);
    Assert.Null(await scenario.Courses.TryGetUnitAsync(scenario.CourseId, unit.RowKey, cancellationToken));
  }

  [Theory]
  [InlineData(6, "Geometry")]
  [InlineData(14, "Geometry")]
  [InlineData(7, "  ")]
  public async Task CreateUnit_InvalidTitleOrYear_RejectsWithoutInserting(int year, string title)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"invalid-create-{year}");
    using var editor = await portal.NewEditorAsync();

    using var response = await editor.PostAsJsonAsync(scenario.CoursePath, new { Title = title, YearGroup = year }, cancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal(scenario.UnitId, Assert.Single(await scenario.Courses.ListUnitsAsync(scenario.CourseId, cancellationToken)).RowKey);
  }

  [Theory]
  [InlineData(false, HttpStatusCode.NotFound)]
  [InlineData(true, HttpStatusCode.BadRequest)]
  public async Task SortUnits_MissingOrDuplicateUnitAfterExistingUnit_PreservesOriginalOrder(bool duplicate, HttpStatusCode status)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"sort-rejected-{duplicate}");
    var existing = await scenario.ReadUnitAsync();
    existing.Order = 1;
    await scenario.Courses.UpdateUnitAsync(existing, cancellationToken);
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = scenario.CourseId, RowKey = "other-unit", Title = "Other unit", YearGroup = 7, Order = 0
    }, cancellationToken);
    using var editor = await portal.NewEditorAsync();

    var order = new[] { scenario.UnitId, duplicate ? scenario.UnitId : "missing-unit" };
    using var response = await editor.PutAsJsonAsync(scenario.CoursePath + "/sort-units", new { order }, cancellationToken);

    Assert.Equal(status, response.StatusCode);
    Assert.Equal(1, (await scenario.ReadUnitAsync()).Order);
  }

  [Theory]
  [InlineData(false)]
  [InlineData(true)]
  public async Task SortUnits_ConcurrentEditOrDeletion_RejectsWholeBatchWithoutOverwritingChanges(bool delete)
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"sort-race-{delete}");
    var unit = await scenario.ReadUnitAsync();
    unit.Title = "Teacher edit";
    await scenario.Courses.UpdateUnitAsync(new UnitEntity
    {
      PartitionKey = scenario.CourseId, RowKey = "other", Title = "Other unit", YearGroup = 7, Order = 1
    }, token);
    using var editor = await portal.NewEditorAsync();
    var tables = (MemoryTableService)portal.Storage.Tables;
    tables.BeforeNextWrite("units", () => delete
      ? scenario.Courses.DeleteUnitAsync(scenario.CourseId, scenario.UnitId)
      : scenario.Courses.UpdateUnitAsync(unit, token));

    using var response = await editor.PutAsJsonAsync(scenario.CoursePath + "/sort-units", new { Order = new[] { "other", scenario.UnitId } }, token);

    Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
    Assert.Equal(1, (await scenario.Courses.TryGetUnitAsync(scenario.CourseId, "other", token)).Order);
    var current = await scenario.ReadUnitAsync();
    if (delete) Assert.Null(current);
    else Assert.Equal(("Teacher edit", 0), (current.Title, current.Order));
  }

  [Theory]
  [InlineData(false, HttpStatusCode.NoContent, 100)]
  [InlineData(true, HttpStatusCode.Conflict, 0)]
  public async Task SortUnits_MultipleBatches_ExposesCommittedPositionsAndPreservesMetadata(bool conflict, HttpStatusCode status, int lastOrder)
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"sort-large-{conflict}");
    var tables = (MemoryTableService)portal.Storage.Tables;
    var table = tables.GetTableClient("units");
    var order = Enumerable.Range(0, 100).Select(i => $"{scenario.CourseId}-{i}").Append(scenario.UnitId).ToArray();
    for (var i = 0; i < 100; i++)
    {
      await table.AddEntityAsync(new TableEntity(scenario.CourseId, order[i])
      {
        ["Title"] = "Other unit", ["YearGroup"] = 7, ["Order"] = i + 1, ["ExtraMetadata"] = "Keep"
      }, token);
    }
    using var editor = await portal.NewEditorAsync();
    using var initial = await editor.GetAsync("/courses/public.json", token);
    if (conflict)
    {
      var unit = await scenario.ReadUnitAsync();
      unit.Title = "Teacher edit";
      tables.BeforeNextWrite("units", () => scenario.Courses.UpdateUnitAsync(unit, token));
    }

    using var response = await editor.PutAsJsonAsync(scenario.CoursePath + "/sort-units", new { order }, token);

    Assert.Equal(status, response.StatusCode);
    Assert.Equal(lastOrder, (await scenario.ReadUnitAsync()).Order);
    var first = (await table.GetEntityAsync<TableEntity>(scenario.CourseId, order[0], cancellationToken: token)).Value;
    Assert.Equal("Keep", first.GetString("ExtraMetadata"));
    Assert.NotNull(first.GetDateTimeOffset(nameof(UnitEntity.EvaluationUpdatedAt)));
    var published = await editor.GetFromJsonAsync<JsonElement>("/courses/public.json", token);
    var visible = Assert.Single(published.GetProperty("units").EnumerateArray(), unit => unit.GetProperty("id").GetString() == order[0]);
    Assert.Equal(0, visible.GetProperty("order").GetInt32());
  }

  [Theory]
  [InlineData("Summer", HttpStatusCode.NoContent, "Summer")]
  [InlineData("Winter", HttpStatusCode.BadRequest, "Spring")]
  public async Task UpdateUnit_TermValue_AppliesOnlySchoolTerms(string value, HttpStatusCode status, string expected)
  {
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"update-term-{value}");
    using var editor = await portal.NewEditorAsync();

    using var response = await editor.PutAsJsonAsync(scenario.UnitPath + "/term", new { Value = value }, TestContext.Current.CancellationToken);

    Assert.Equal(status, response.StatusCode);
    Assert.Equal(expected, (await scenario.ReadUnitAsync()).Term);
  }

  [Theory]
  [InlineData(-1, HttpStatusCode.BadRequest)]
  [InlineData(0, HttpStatusCode.NoContent)]
  [InlineData(99, HttpStatusCode.NoContent)]
  [InlineData(100, HttpStatusCode.BadRequest)]
  public async Task UpdateCourse_AdminAssignmentLength_EnforcesInclusiveRange(int value, HttpStatusCode status)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"assignment-length-{value}");
    using var editor = await portal.NewEditorAsync(Roles.Admin);

    using var response = await editor.PutAsJsonAsync(scenario.CoursePath + "/assignment-length", new { Value = value.ToString() }, cancellationToken);

    Assert.Equal(status, response.StatusCode);
    var course = await scenario.Courses.TryGetCourseAsync(scenario.CourseId, cancellationToken);
    Assert.Equal(status == HttpStatusCode.NoContent ? value : 0, course.AssignmentLength);
  }

  [Theory]
  [InlineData("intent", "other@example.test")]
  [InlineData("icon", "teacher@example.test")]
  [InlineData("assignment-length", "teacher@example.test")]
  public async Task UpdateCourse_InsufficientPermission_ReturnsForbiddenAndPreservesCourse(string property, string leader)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, $"permission-{property}", leader);
    using var editor = await portal.NewEditorAsync();

    using var response = await editor.PutAsJsonAsync(scenario.CoursePath + "/" + property, new { Value = "1" }, cancellationToken);

    Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    var course = await scenario.Courses.TryGetCourseAsync(scenario.CourseId, cancellationToken);
    Assert.Null(course.Intent);
    Assert.Null(course.Icon);
    Assert.Equal(0, course.AssignmentLength);
  }

  [Fact]
  public async Task UpdateMetadata_ContentAndLinkEdits_InvalidateOnlyAffectedEvaluationSections()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, "metadata");
    using var admin = await portal.NewEditorAsync(Roles.Admin);
    async Task SaveAsync(string path, string value)
    {
      using var response = await admin.PutAsJsonAsync(path, new { value }, token);
      Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    await SaveAsync(scenario.CoursePath + "/intent", " Investigate shape ");
    await SaveAsync(scenario.CoursePath + "/specification", " KS3 ");
    var course = await scenario.Courses.TryGetCourseAsync(scenario.CourseId, token);
    Assert.Equal(("Investigate shape", "KS3"), (course.Intent, course.Specification));
    Assert.NotNull(course.EvaluationUpdatedAt);
    await SaveAsync(scenario.CoursePath + "/icon", "school");
    var updated = await scenario.Courses.TryGetCourseAsync(scenario.CourseId, token);
    Assert.Equal("school", updated.Icon);
    Assert.Equal(course.EvaluationUpdatedAt, updated.EvaluationUpdatedAt);

    await SaveAsync(scenario.UnitPath + "/rename", " Geometry ");
    await SaveAsync(scenario.UnitPath + "/why-this", "Explore angles");
    await SaveAsync(scenario.UnitPath + "/why-now", "Build on fractions");
    var unit = await scenario.ReadUnitAsync();
    Assert.Equal(("Geometry", "Explore angles", "Build on fractions"), (unit.Title, unit.WhyThis, unit.WhyNow));
    Assert.NotNull(unit.EvaluationUpdatedAt);
    await SaveAsync(scenario.UnitPath + "/rename", "Geometry");
    await SaveAsync(scenario.UnitPath + "/scheme-url", " https://example.test/plan ");
    await SaveAsync(scenario.UnitPath + "/assessment-url", "https://example.test/test");
    await SaveAsync(scenario.UnitPath + "/mark-scheme-url", "https://example.test/answers");
    var linked = await scenario.ReadUnitAsync();
    Assert.Equal(unit.EvaluationUpdatedAt, linked.EvaluationUpdatedAt);
    Assert.Equal(("https://example.test/plan", "https://example.test/test", "https://example.test/answers"),
      (linked.SchemeUrl, linked.AssessmentUrl, linked.MarkSchemeUrl));
  }

  [Theory]
  [InlineData("a", HttpStatusCode.BadRequest)]
  [InlineData(",0", HttpStatusCode.BadRequest)]
  [InlineData("a,3", HttpStatusCode.BadRequest)]
  [InlineData("a,1;a,0", HttpStatusCode.BadRequest)]
  [InlineData("a,2", HttpStatusCode.Forbidden)]
  public async Task UpdateChecklist_TeacherEdits_RejectsInvalidStatusesAndNewExemptions(string value, HttpStatusCode expected)
  {
    var scenario = await CourseEditorScenario.CreateAsync(portal, "checklist");
    using var editor = await portal.NewEditorAsync();
    var path = scenario.UnitPath + "/checklist";
    using var saved = await editor.PutAsJsonAsync(path, new { value = "a,1;b,0" }, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);

    using var response = await editor.PutAsJsonAsync(path, new { value }, TestContext.Current.CancellationToken);

    Assert.Equal(expected, response.StatusCode);
    Assert.Equal("a,1;b,0", (await scenario.ReadUnitAsync()).Checklist);
  }

  [Fact]
  public async Task UpdateBromcomLinks_UnconfiguredProvider_AllowsClearingButRejectsNewMappings()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CourseEditorScenario.CreateAsync(portal, "bromcom-links");
    var course = await scenario.Courses.TryGetCourseAsync(scenario.CourseId, token);
    course.BromcomSubject = "Maths";
    await scenario.Courses.UpdateCourseAsync(course, token);
    var unit = await scenario.ReadUnitAsync();
    unit.BromcomColumn = "Maths|7|Spring|1";
    await scenario.Courses.UpdateUnitAsync(unit, token);
    using var admin = await portal.NewEditorAsync(Roles.Admin);
    var subject = scenario.CoursePath + "/bromcom-subject";
    var column = scenario.UnitPath + "/bromcom-column";

    using var badSubject = await admin.PutAsJsonAsync(subject, new { value = "Physics" }, token);
    using var badColumn = await admin.PutAsJsonAsync(column, new { value = "Maths|7|Spring|2" }, token);
    Assert.Equal(HttpStatusCode.BadRequest, badSubject.StatusCode);
    Assert.Equal(HttpStatusCode.BadRequest, badColumn.StatusCode);
    Assert.Equal(unit.BromcomColumn, (await scenario.ReadUnitAsync()).BromcomColumn);
    Assert.Equal(course.BromcomSubject, (await scenario.Courses.TryGetCourseAsync(scenario.CourseId, token)).BromcomSubject);

    using var clearColumn = await admin.PutAsJsonAsync(column, new { value = "" }, token);
    using var clearSubject = await admin.PutAsJsonAsync(subject, new { value = "" }, token);
    Assert.Equal(HttpStatusCode.OK, clearColumn.StatusCode);
    Assert.Equal(HttpStatusCode.OK, clearSubject.StatusCode);
    Assert.Empty((await scenario.ReadUnitAsync()).BromcomColumn);
    Assert.Empty((await scenario.Courses.TryGetCourseAsync(scenario.CourseId, token)).BromcomSubject);
  }

  [Fact]
  public async Task UpdateUnit_MissingAntiforgeryToken_RejectsAndPreservesTitle()
  {
    var scenario = await CourseEditorScenario.CreateAsync(portal, "missing-token");
    using var editor = portal.NewClient(Roles.Teacher);

    using var response = await editor.PutAsJsonAsync(scenario.UnitPath + "/rename", new { Value = "Changed" }, TestContext.Current.CancellationToken);

    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    Assert.Equal("First unit", (await scenario.ReadUnitAsync()).Title);
  }
}
