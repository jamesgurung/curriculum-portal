using System.Net;
using System.Text.Json;
using System.Xml.Linq;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Curriculum;

[Collection<ReadOnlyPortal>]
[Trait("Category", "Integration"), Trait("Feature", "Curriculum")]
public sealed class PublicCurriculumTests(AppFactory factory)
{
  [Fact]
  public async Task GetPublicCurriculum_Anonymous_ReturnsCacheableCoursesAndPublicUnitFields()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient();
    using var response = await client.GetAsync("/courses/public.json", cancellationToken);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("application/json", response.Content.Headers.ContentType.MediaType);
    Assert.True(response.Headers.CacheControl.Public);
    Assert.Equal(TimeSpan.FromDays(1), response.Headers.CacheControl.MaxAge);
    var json = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
    var course = Assert.Single(json.GetProperty("courses").EnumerateArray());
    Assert.Equal("Algebra", course.GetProperty("name").GetString());
    var unit = Assert.Single(json.GetProperty("units").EnumerateArray());
    Assert.Equal("Equations", unit.GetProperty("title").GetString());
    Assert.False(unit.TryGetProperty("markSchemeUrl", out _));
  }

  [Theory]
  [InlineData("strong", HttpStatusCode.NotModified)]
  [InlineData("weak", HttpStatusCode.NotModified)]
  [InlineData("*", HttpStatusCode.NotModified)]
  [InlineData("\"old\"", HttpStatusCode.OK)]
  public async Task GetPublicCurriculum_ConditionalRequest_HonoursValidator(string validator, HttpStatusCode expected)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient();
    using var initial = await client.GetAsync("/courses/public.json", cancellationToken);
    var tag = initial.Headers.ETag.Tag;
    client.DefaultRequestHeaders.IfNoneMatch.ParseAdd(validator switch { "strong" => tag, "weak" => "W/" + tag, _ => validator });
    using var response = await client.GetAsync("/courses/public.json", cancellationToken);
    Assert.Equal(expected, response.StatusCode);
    Assert.Equal(tag, response.Headers.ETag.Tag);
    if (expected == HttpStatusCode.NotModified) Assert.Empty(await response.Content.ReadAsByteArrayAsync(cancellationToken));
  }

  [Fact]
  public async Task OpenUnit_Anonymous_RendersNavigableUnitWithoutJavaScript()
  {
    using var client = factory.NewClient();
    var html = await client.GetStringAsync($"/courses/algebra/{AppFactory.UnitId}", TestContext.Current.CancellationToken);
    Assert.Contains("<h1 class=\"unit-title\">Equations</h1>", html);
    Assert.Contains("href=\"/courses/algebra\" aria-label=\"Back to course\"", html);
    Assert.Contains($"rel=\"canonical\" href=\"https://school.example.test/courses/algebra/{AppFactory.UnitId}\"", html);
  }

  [Theory]
  [InlineData("/courses/missing")]
  [InlineData("/courses/algebra/missing")]
  [InlineData("/courses/algebra/" + AppFactory.UnitId + "/unknown")]
  [InlineData("/keyknowledge?unit=short")]
  public async Task OpenCurriculum_InvalidResource_ReturnsNotFound(string path)
  {
    using var client = factory.NewClient();
    using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);
    Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
  }

  [Fact]
  public async Task GetKeyKnowledge_UnchangedSinceLastResponse_ReturnsNotModified()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient();
    var path = $"/keyknowledge?unit={AppFactory.UnitId}";
    using var initial = await client.GetAsync(path, cancellationToken);
    Assert.Equal(HttpStatusCode.OK, initial.StatusCode);
    Assert.Equal(TimeSpan.FromHours(1), initial.Headers.CacheControl.MaxAge);
    Assert.NotNull(initial.Content.Headers.LastModified);
    client.DefaultRequestHeaders.IfModifiedSince = initial.Content.Headers.LastModified;
    using var response = await client.GetAsync(path, cancellationToken);
    Assert.Equal(HttpStatusCode.NotModified, response.StatusCode);
    Assert.Empty(await response.Content.ReadAsByteArrayAsync(cancellationToken));
  }

  [Fact]
  public async Task GetDiscoveryFiles_Anonymous_ListsCanonicalPublicPages()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient();
    var robots = await client.GetStringAsync("/robots.txt", cancellationToken);
    Assert.Contains("Sitemap: https://school.example.test/sitemap.xml", robots);
    Assert.Contains("Disallow: /", robots);
    var sitemap = XDocument.Parse(await client.GetStringAsync("/sitemap.xml", cancellationToken));
    var paths = sitemap.Descendants(XName.Get("loc", "http://www.sitemaps.org/schemas/sitemap/0.9")).Select(element => element.Value);
    Assert.Equal(["https://school.example.test/courses", "https://school.example.test/courses/algebra",
      $"https://school.example.test/courses/algebra/{AppFactory.UnitId}"], paths);
  }

  [Theory]
  [InlineData("/images/school-logo.png", "logo")]
  [InlineData("/images/school-logo-navbar.png", "navbar")]
  public async Task GetSchoolLogo_Anonymous_ReturnsConfiguredImageWithLongCache(string path, string fixtureBytes)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    using var client = factory.NewClient();
    using var response = await client.GetAsync(path, cancellationToken);
    Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    Assert.Equal("image/png", response.Content.Headers.ContentType.MediaType);
    Assert.Equal(TimeSpan.FromDays(365), response.Headers.CacheControl.MaxAge);
    Assert.Equal(fixtureBytes, await response.Content.ReadAsStringAsync(cancellationToken));
  }
}
