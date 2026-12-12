using System.Net;
using System.Text.Json;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.AI;

[Trait("Category", "Integration")]
[Trait("Feature", "AI")]
public class CoverImageTests(OpenAIEndpoint endpoint) : IClassFixture<OpenAIEndpoint>
{
  [Theory]
  [InlineData("UklGRhwAAABXRUJQVlA4TBAAAAAvAgAAAAdQwChg/wMR0f8A", true)] // 3-by-1 solid WebP
  [InlineData("aW52YWxpZA==", false)]
  public async Task GenerateCourseImages_ImageProviderResponse_PersistsOnlyValidWebpImages(string encoded, bool success)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var curriculum = await CurriculumScenario.CreateAsync();
    await curriculum.AddCourseAsync();
    await curriculum.Courses.UpdateUnitAsync(new() { PartitionKey = "science", RowKey = "unit", Title = "Circuits" }, cancellationToken);
    var course = await curriculum.Courses.TryGetCourseAsync("science", cancellationToken);
    var units = await curriculum.Courses.ListUnitsAsync("science", cancellationToken);
    var script = endpoint.RespondWith("""{"description":"A working circuit.","summary":"Close view of a closed circuit"}""");
    var calls = 0;
    using var images = new StubHttpHandler(request =>
    {
      Assert.Equal(HttpMethod.Post, request.Method);
      Assert.Equal("/openai/v1/images/generations", request.RequestUri.AbsolutePath);
      calls++;
      return new(HttpStatusCode.OK) { Content = JsonContent.Create(new { data = new[] { new { b64_json = encoded } } }) };
    });
    using var scenario = new AIScenario(script, curriculum.Courses, http: images);
    var progress = new List<(int, int)>();
    var result = JsonSerializer.SerializeToElement(await scenario.AI.GenerateCourseImagesAsync(course, units,
      (done, total) => progress.Add((done, total)), TestContext.Current.CancellationToken));
    Assert.Equal(1, calls);
    Assert.Equal([(0, 1), (1, 1)], progress);
    Assert.Equal(success ? 1 : 0, result.GetProperty("generated").GetInt32());
    var unit = await curriculum.Courses.TryGetUnitAsync("science", "unit", cancellationToken);
    Assert.Equal(success, unit.HasImage);
    var container = curriculum.Storage.Blobs.GetBlobContainerClient("images");
    foreach (var width in new[] { 384, 768, 1536 })
      Assert.Equal(success, (await container.GetBlobClient($"unit.{width}.webp").ExistsAsync(cancellationToken)).Value);

    if (success)
    {
      Assert.Empty(result.GetProperty("failures").EnumerateArray());
      Assert.Equal(unit.ImageUrl, Assert.Single(result.GetProperty("images").EnumerateArray()).GetProperty("imageUrl").GetString());
    }
    else
    {
      Assert.Empty(result.GetProperty("images").EnumerateArray());
      var failure = Assert.Single(result.GetProperty("failures").EnumerateArray());
      Assert.Equal("unit", failure.GetProperty("unitId").GetString());
      Assert.Contains("retry", failure.GetProperty("message").GetString());
    }
  }
}
