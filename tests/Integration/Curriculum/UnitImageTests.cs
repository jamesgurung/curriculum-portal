using Azure.Storage.Blobs.Models;
using CurriculumPortal.Tests.Infrastructure;
using SkiaSharp;

namespace CurriculumPortal.Tests.Integration.Curriculum;

[Trait("Category", "Integration")]
[Trait("Feature", "Curriculum")]
[Trait("Infrastructure", "InProcess")]
public class UnitImageTests
{
  private static readonly BinaryData Cover = BinaryData.FromBytes(Convert.FromBase64String("UklGRhwAAABXRUJQVlA4TA8AAAAvAgAAAAcQUcD+ByKi/wEA"));
  // A 32 x 32 gradient with the last five bytes missing. The WebP header is intact.
  private static readonly BinaryData TruncatedCover = BinaryData.FromBytes(Convert.FromBase64String(
    "UklGRqAAAABXRUJQVlA4IJQAAADQBQCdASogACAAPmUWk0ckERCN+EAGRLYeRlAboAEsX4hqDxj8ZroO0ACP8BRq53JdtS/8lZgAAP79H1s8CeH77lE2YDFP" +
    "Kf/9wWGIM1yBpnarbeN+6mIv97xP9YL/5vuHuzYf0/MZMz2VOO19gfYj3/MnNrcb2tWgHCWeArX96l0iSzU/md4ci9huU4BNEA=="));
  private readonly UnitEntity _unit = new() { PartitionKey = "science", RowKey = "energy" };

  [Theory]
  [InlineData(384, 128)]
  [InlineData(768, 256)]
  public async Task UploadUnitImage_NewCover_WritesPublicWebpThumbnail(int width, int height)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.Courses.UpdateUnitAsync(_unit, cancellationToken);
    await scenario.Courses.PrepareImageContainerAsync(cancellationToken);

    Assert.True(await scenario.Courses.UploadUnitImageAsync(_unit, Cover, cancellationToken));

    var images = scenario.Storage.Blobs.GetBlobContainerClient("images");
    var thumbnail = (await images.GetBlobClient($"energy.{width}.webp").DownloadContentAsync(cancellationToken)).Value;
    using var bitmap = SKBitmap.Decode(thumbnail.Content.ToArray());
    Assert.Equal((width, height), (bitmap.Width, bitmap.Height));
    Assert.Equal("image/webp", thumbnail.Details.ContentType);
    Assert.Equal("public, max-age=604800", thumbnail.Details.CacheControl);
    Assert.Equal(PublicAccessType.Blob, (await images.GetAccessPolicyAsync(cancellationToken: cancellationToken)).Value.BlobPublicAccess);
    Assert.True((await scenario.Courses.TryGetUnitAsync("science", "energy", cancellationToken)).HasImage);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task RestoreUnitImage_OriginalAvailability_DeterminesThumbnailRecovery(bool originalExists)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.Courses.UpdateUnitAsync(_unit, cancellationToken);
    var images = scenario.Storage.Blobs.GetBlobContainerClient("images");
    if (originalExists)
      await images.GetBlobClient("energy.1536.webp").UploadAsync(Cover, true, cancellationToken);

    var restored = await scenario.Courses.RestoreUnitImageAsync(_unit, cancellationToken);

    Assert.Equal(originalExists, restored);
    Assert.Equal(originalExists, (await images.GetBlobClient("energy.384.webp").ExistsAsync(cancellationToken)).Value);
    Assert.Equal(originalExists, (await images.GetBlobClient("energy.768.webp").ExistsAsync(cancellationToken)).Value);
    Assert.Equal(originalExists, (await scenario.Courses.TryGetUnitAsync("science", "energy", cancellationToken)).HasImage);
  }

  [Fact]
  public async Task PrepareImageContainer_ExistingPrivateContainer_RejectsInaccessibleCoverImages()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    var images = scenario.Storage.Blobs.GetBlobContainerClient("images");
    await images.CreateIfNotExistsAsync(PublicAccessType.None, cancellationToken: cancellationToken);

    var error = await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Courses.PrepareImageContainerAsync(cancellationToken));

    Assert.Equal("The images container must allow public blob access without public container listing.", error.Message);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task UploadUnitImage_ExistingCover_KeepsTheOriginal(bool validRetry)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.Courses.UpdateUnitAsync(_unit, cancellationToken);
    var original = scenario.Storage.Blobs.GetBlobContainerClient("images").GetBlobClient("energy.1536.webp");
    var saved = await original.UploadAsync(Cover, true, cancellationToken);
    var retry = validRetry ? Cover : BinaryData.FromString("ignored");

    var created = await scenario.Courses.UploadUnitImageAsync(_unit, retry, cancellationToken);

    Assert.False(created);
    var stored = (await original.DownloadContentAsync(cancellationToken)).Value;
    Assert.Equal(saved.Value.ETag, stored.Details.ETag);
    Assert.Equal(Cover.ToArray(), stored.Content.ToArray());
    Assert.True((await scenario.Courses.TryGetUnitAsync("science", "energy", cancellationToken)).HasImage);
  }

  [Fact]
  public async Task DeleteUnitImage_PublishedCover_RemovesImagesAndClearsUnitMetadata()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.Courses.UpdateUnitAsync(_unit, cancellationToken);
    await scenario.Courses.UpdateUnitImageSceneSummaryAsync(_unit, "A battery", cancellationToken);
    await scenario.Courses.UploadUnitImageAsync(_unit, Cover, cancellationToken);

    await scenario.Courses.DeleteUnitImageAsync(_unit, cancellationToken);

    var saved = await scenario.Courses.TryGetUnitAsync("science", "energy", cancellationToken);
    Assert.False(saved.HasImage);
    Assert.Equal(string.Empty, saved.ImageSceneSummary);
    Assert.Null(saved.ImageUrl);
    var images = scenario.Storage.Blobs.GetBlobContainerClient("images");
    foreach (var width in new[] { 384, 768, 1536 })
      Assert.False((await images.GetBlobClient($"energy.{width}.webp").ExistsAsync(cancellationToken)).Value);
  }

  [Theory]
  [InlineData(true)]
  [InlineData(false)]
  public async Task UploadUnitImage_ValidRetryAfterCorruptWebp_SavesTheReplacement(bool truncatedPixels)
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.Courses.UpdateUnitAsync(_unit, cancellationToken);
    var corrupt = truncatedPixels ? TruncatedCover : BinaryData.FromBytes("RIFF\u0004\0\0\0WEBP"u8.ToArray());
    var original = scenario.Storage.Blobs.GetBlobContainerClient("images").GetBlobClient("energy.1536.webp");
    await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Courses.UploadUnitImageAsync(_unit, corrupt, cancellationToken));
    Assert.False((await original.ExistsAsync(cancellationToken)).Value);
    Assert.False((await scenario.Courses.TryGetUnitAsync("science", "energy", cancellationToken)).HasImage);

    Assert.True(await scenario.Courses.UploadUnitImageAsync(_unit, Cover, cancellationToken));

    Assert.Equal(Cover.ToArray(), (await original.DownloadContentAsync(cancellationToken)).Value.Content.ToArray());
    Assert.True((await scenario.Courses.TryGetUnitAsync("science", "energy", cancellationToken)).HasImage);
  }

  [Fact]
  public async Task RestoreUnitImage_TruncatedPixels_LeavesCoverUnpublished()
  {
    var token = TestContext.Current.CancellationToken;
    var scenario = await CurriculumScenario.CreateAsync();
    await scenario.Courses.UpdateUnitAsync(_unit, token);
    var images = scenario.Storage.Blobs.GetBlobContainerClient("images");
    await images.GetBlobClient("energy.1536.webp").UploadAsync(TruncatedCover, true, token);

    await Assert.ThrowsAsync<InvalidOperationException>(() => scenario.Courses.RestoreUnitImageAsync(_unit, token));

    Assert.False((await images.GetBlobClient("energy.384.webp").ExistsAsync(token)).Value);
    Assert.False((await scenario.Courses.TryGetUnitAsync("science", "energy", token)).HasImage);
  }
}
