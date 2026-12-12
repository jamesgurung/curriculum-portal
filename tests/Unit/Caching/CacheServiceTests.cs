namespace CurriculumPortal.Tests.Unit.Caching;

[Trait("Category", "Unit")]
[Trait("Feature", "Caching")]
public class CacheServiceTests
{
  [Fact]
  public async Task GetCachedDataAsync_RepeatedRead_ReturnsOriginalDataAndTimestamp()
  {
    var cache = new CacheService();
    var calls = 0;
    var first = await cache.GetCachedDataAsync("checklist", () =>
    {
      calls++;
      return Task.FromResult(new ChecklistItemConfig { Id = "map", Title = "Map", Required = true });
    });
    var second = await cache.GetCachedDataAsync<ChecklistItemConfig>("checklist", () => throw new InvalidOperationException());

    Assert.Equal("""{"id":"map","title":"Map","required":true}""", first.Data);
    Assert.Equal(TimeSpan.Zero, first.LastUpdated.Offset);
    Assert.Equal(0L, first.LastUpdated.Ticks % TimeSpan.TicksPerSecond);
    Assert.Equal(first, second);
    Assert.Equal(1, calls);
  }

  [Fact]
  public async Task GetCachedDataAsync_RetrievalFails_RetriesOnNextRead()
  {
    var cache = new CacheService();
    await Assert.ThrowsAsync<IOException>(() => cache.GetCachedDataAsync("course", () => Task.FromException<int>(new IOException())));

    var (Data, LastUpdated) = await cache.GetCachedDataAsync("course", () => Task.FromResult(42));

    Assert.Equal("42", Data);
  }

  [Fact]
  public async Task Update_ExistingKey_ReplacesCachedData()
  {
    var cache = new CacheService();
    await cache.GetCachedDataAsync("course", () => Task.FromResult(1));
    cache.Update("course", "2");

    var (Data, LastUpdated) = await cache.GetCachedDataAsync<int>("course", () => throw new InvalidOperationException());

    Assert.Equal("2", Data);
  }

  [Fact]
  public async Task Invalidate_SelectedKeys_RefreshesOnlyThoseKeys()
  {
    var cache = new CacheService();
    cache.Update("course", "1");
    cache.Update("Course", "2");
    cache.Update("unit", "3");
    cache.Invalidate("course", "unit", "missing");

    Assert.Equal("4", (await cache.GetCachedDataAsync("course", () => Task.FromResult(4))).Data);
    Assert.Equal("2", (await cache.GetCachedDataAsync("Course", () => Task.FromResult(5))).Data);
    Assert.Equal("6", (await cache.GetCachedDataAsync("unit", () => Task.FromResult(6))).Data);
  }

  [Fact]
  public async Task Clear_MultipleKeys_RefreshesAllEntries()
  {
    var cache = new CacheService();
    cache.Update("first", "1");
    cache.Update("second", "2");

    cache.Clear();

    Assert.Equal("3", (await cache.GetCachedDataAsync("first", () => Task.FromResult(3))).Data);
    Assert.Equal("4", (await cache.GetCachedDataAsync("second", () => Task.FromResult(4))).Data);
  }
}
