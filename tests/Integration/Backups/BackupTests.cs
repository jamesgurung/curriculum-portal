using System.IO.Compression;
using Azure.Data.Tables;
using CsvHelper;
using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.Backups;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "Backups")]
public class BackupTests
{
  private readonly TestStorage _storage = new();

  [Fact]
  public async Task CreateBackup_CancelledExport_PropagatesCancellation()
  {
    var service = new BackupService(_storage.Blobs, _storage.Tables);

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.CreateBackupAsync(new CancellationToken(canceled: true)));
  }

  [Fact]
  public async Task CreateBackup_MixedConfigAndCurriculumBlobs_ExportsContentAndOmitsPrivateConfig()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var config = _storage.Blobs.GetBlobContainerClient("config");
    foreach (var name in new[] { "serviceaccount.json", "keys.xml", "holidays.csv" })
      await config.GetBlobClient(name).UploadAsync(BinaryData.FromString("fixture"), true, cancellationToken);
    var bytes = new byte[] { 0, 19, 255 };
    await _storage.Blobs.GetBlobContainerClient("curriculum").GetBlobClient("unit/lesson 1.txt").UploadAsync(BinaryData.FromBytes(bytes), true, cancellationToken);
    var service = new BackupService(_storage.Blobs, _storage.Tables);

    var (stream, nameOfArchive) = await service.CreateBackupAsync(TestContext.Current.CancellationToken);
    await using var output = stream;
    using var zip = new ZipArchive(stream, ZipArchiveMode.Read);

    Assert.Matches(@"^curriculumportal-\d{4}-\d{2}-\d{2}\.zip$", nameOfArchive);
    Assert.Equal(["blobs/config/holidays.csv", "blobs/curriculum/unit%2Flesson%201.txt"], zip.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));
    await using var entry = await zip.GetEntry("blobs/curriculum/unit%2Flesson%201.txt").OpenAsync(TestContext.Current.CancellationToken);
    using var copy = new MemoryStream();
    await entry.CopyToAsync(copy, TestContext.Current.CancellationToken);
    Assert.Equal(bytes, copy.ToArray());
  }

  [Fact]
  public async Task CreateBackup_TableWithOptionalColumns_WritesTypedCsvAndEscapesText()
  {
    var cancellationToken = TestContext.Current.CancellationToken;
    var table = _storage.Tables.GetTableClient("results");
    await table.AddEntityAsync(new TableEntity("scores", "a") { ["Mark"] = 7, ["Name"] = "Doe, Sue" }, cancellationToken);
    await table.AddEntityAsync(new TableEntity("scores", "b")
    {
      ["Passed"] = true, ["Count"] = 3000000000L, ["Average"] = 4.25,
      ["Reference"] = Guid.Parse("8ad00bee-abcd-4c2d-8123-2a18c4e8b879"),
      ["Recorded"] = new DateTimeOffset(2026, 7, 1, 13, 15, 0, TimeSpan.FromHours(1)),
      ["Reviewed"] = new DateTime(2026, 7, 1, 14, 0, 0, DateTimeKind.Utc),
      ["Signature"] = new byte[] { 0, 255 }, ["Attachment"] = BinaryData.FromString("abc")
    }, cancellationToken);
    var service = new BackupService(_storage.Blobs, _storage.Tables);

    var (stream, _) = await service.CreateBackupAsync(TestContext.Current.CancellationToken);
    await using var output = stream;
    using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
    using var reader = new StreamReader(await zip.GetEntry("tables/results.csv").OpenAsync(TestContext.Current.CancellationToken));
    using var csv = CsvReader.Create(reader, new CsvReaderOptions { HasHeader = true, Separator = ',' });
    csv.ReadHeader();
    string Field(string name)
    {
      Assert.True(csv.TryGetFieldIndex(name, out var index), $"Missing column {name}");
      return csv.GetString(index);
    }

    Assert.True(csv.Read());
    Assert.Equal("scores", Field("PartitionKey"));
    Assert.Equal("a", Field("RowKey"));
    Assert.Equal("7", Field("Mark"));
    Assert.Equal("Edm.Int32", Field("Mark@type"));
    Assert.Equal("Doe, Sue", Field("Name"));
    Assert.Equal("Edm.Boolean", Field("Passed@type"));
    Assert.Equal("Edm.Int64", Field("Count@type"));
    Assert.Equal("Edm.Double", Field("Average@type"));
    Assert.Equal("Edm.Guid", Field("Reference@type"));
    Assert.Equal("Edm.DateTime", Field("Recorded@type"));
    Assert.Equal("Edm.DateTime", Field("Reviewed@type"));
    Assert.Equal("Edm.Binary", Field("Signature@type"));
    Assert.Equal("Edm.Binary", Field("Attachment@type"));
    Assert.True(csv.Read());
    Assert.Equal("b", Field("RowKey"));
    Assert.Equal("true", Field("Passed"));
    Assert.Equal("3000000000", Field("Count"));
    Assert.Equal("4.25", Field("Average"));
    Assert.Equal("8ad00bee-abcd-4c2d-8123-2a18c4e8b879", Field("Reference"));
    Assert.Equal("2026-07-01T12:15:00.0000000Z", Field("Recorded"));
    Assert.Equal("2026-07-01T14:00:00.0000000Z", Field("Reviewed"));
    Assert.Equal("AP8=", Field("Signature"));
    Assert.Equal("YWJj", Field("Attachment"));
    Assert.Equal(string.Empty, Field("Mark"));
    Assert.Equal(string.Empty, Field("Passed@type"));
    Assert.False(csv.Read());
  }
}
