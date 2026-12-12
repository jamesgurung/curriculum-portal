using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using CsvHelper;

namespace CurriculumPortal;

public class ConfigService(AppOptions options, BlobServiceClient blobServiceClient)
{
  private static readonly SemaphoreSlim LoadLock = new(1, 1);
  private readonly BlobContainerClient _configClient = blobServiceClient.GetBlobContainerClient("config");
  private readonly ImmutableHashSet<string> _adminEmails = options.AdminEmailAddresses.ToImmutableHashSet(StringComparer.OrdinalIgnoreCase);
  private volatile Snapshot _snapshot;

  private sealed record Rosters(IReadOnlyList<User> Teachers, IReadOnlyList<User> Students)
  {
    public IReadOnlyDictionary<string, User> UsersByEmail { get; } =
      Teachers.Concat(Students).ToDictionary(user => user.Email, StringComparer.OrdinalIgnoreCase);
    public IReadOnlyDictionary<string, User> UsersById { get; } =
      Teachers.Concat(Students).ToDictionary(user => user.DirectoryId, StringComparer.Ordinal);
  }

  private sealed record Snapshot(Rosters Rosters, IReadOnlySet<string> SeniorLeaders, IReadOnlyList<Holiday> Holidays,
    IReadOnlyList<ChecklistItemConfig> ChecklistItems, byte[] SchoolLogoBytes, byte[] SchoolNavbarLogoBytes);

  public byte[] SchoolLogoBytes => _snapshot?.SchoolLogoBytes;
  public byte[] SchoolNavbarLogoBytes => _snapshot?.SchoolNavbarLogoBytes;
  public IReadOnlyDictionary<string, User> UsersByEmail => _snapshot?.Rosters.UsersByEmail ?? ImmutableDictionary<string, User>.Empty;
  internal IReadOnlyDictionary<string, User> UsersById => _snapshot?.Rosters.UsersById ?? ImmutableDictionary<string, User>.Empty;
  public IReadOnlyList<User> Teachers => _snapshot?.Rosters.Teachers;
  public IReadOnlyList<User> Students => _snapshot?.Rosters.Students;
  public IReadOnlySet<string> SeniorLeaders => _snapshot?.SeniorLeaders ?? ImmutableHashSet<string>.Empty;
  public IReadOnlyList<Holiday> Holidays => _snapshot?.Holidays ?? [];
  public IReadOnlyList<ChecklistItemConfig> ChecklistItems => _snapshot?.ChecklistItems ?? [];

  public Task LoadAsync() => LoadAsync(false);

  public Task ReloadAsync() => LoadAsync(true);

  internal async Task<string> TryImportRostersAsync(string teachersCsv, string studentsCsv)
  {
    Rosters rosters;
    try
    {
      var teachers = ParseUsers(teachersCsv, true, validateUpload: true);
      var students = ParseUsers(studentsCsv, false, validateUpload: true);
      if (teachers.Count == 0) return "teachers.csv must contain at least one teacher with an email address.";
      if (students.Count == 0) return "students.csv must contain at least one student with an email address.";
      if (teachers.DistinctBy(teacher => teacher.Id).Count() != teachers.Count)
        return "teachers.csv contains duplicate teacher IDs.";
      if (students.DistinctBy(student => student.Id).Count() != students.Count)
        return "students.csv contains duplicate student IDs.";
      rosters = new Rosters(teachers, students);
    }
    catch (CsvFormatException)
    {
      return "Invalid CSV format. Check the quoting and number of fields in each roster.";
    }
    catch (InvalidDataException ex)
    {
      return ex.Message;
    }
    catch (ArgumentException)
    {
      return "Each email address must be unique across both rosters.";
    }

    await LoadAsync(true, (rosters, teachersCsv, studentsCsv));
    return null;
  }

  private async Task LoadAsync(bool forceRefresh, (Rosters Rosters, string TeachersCsv, string StudentsCsv)? import = null)
  {
    if (_snapshot is not null && !forceRefresh) return;
    await LoadLock.WaitAsync();
    try
    {
      if (_snapshot is not null && !forceRefresh) return;

      var rosters = import?.Rosters ?? new Rosters(
        ParseUsers(await ReadBlobAsync("teachers.csv"), true),
        ParseUsers(await ReadBlobAsync("students.csv"), false));
      var next = new Snapshot(rosters,
        ParseEmailList(await ReadBlobAsync("seniorleaders.csv")),
        ParseHolidays(await ReadBlobAsync("holidays.csv")),
        ParseChecklistItems(await ReadBlobAsync("checklist.json")),
        (await _configClient.GetBlobClient("school-logo.png").DownloadContentAsync()).Value.Content.ToArray(),
        (await _configClient.GetBlobClient("school-logo-navbar.png").DownloadContentAsync()).Value.Content.ToArray());

      if (import is { } upload)
      {
        await UpdateDataFileAsync("teachers.csv", upload.TeachersCsv);
        await UpdateDataFileAsync("students.csv", upload.StudentsCsv);
      }
      _snapshot = next;
    }
    finally
    {
      LoadLock.Release();
    }
  }

  public async Task UpdateDataFileAsync(string fileName, string content)
  {
    ArgumentNullException.ThrowIfNull(fileName);
    ArgumentNullException.ThrowIfNull(content);
    var blobClient = _configClient.GetBlobClient(fileName);
    using var stream = new MemoryStream(Encoding.UTF8.GetBytes(content));
    await blobClient.UploadAsync(stream, true);
  }

  public async Task<string> ReadBlobAsync(string blobName, CancellationToken cancellationToken = default)
  {
    var response = await _configClient.GetBlobClient(blobName).DownloadContentAsync(cancellationToken);
    return Encoding.UTF8.GetString(response.Value.Content.ToArray());
  }

  public async Task<IReadOnlySet<int>> GetExemptionsAsync(CancellationToken cancellationToken = default) =>
    ParseExemptions(await ReadBlobAsync("exemptions.csv", cancellationToken));

  public async Task<bool> TrySetExemptionAsync(int studentId, bool exempt, CancellationToken cancellationToken)
  {
    var blob = _configClient.GetBlobClient("exemptions.csv");
    for (var attempt = 0; attempt < 3; attempt++)
    {
      var download = (await blob.DownloadContentAsync(cancellationToken)).Value;
      var ids = ParseExemptions(download.Content.ToString());
      if (!(exempt ? ids.Add(studentId) : ids.Remove(studentId))) return true;

      var csv = new StringBuilder().AppendLine("UserId");
      foreach (var id in ids.Order())
        csv.AppendLine(id.ToString(CultureInfo.InvariantCulture));

      try
      {
        await blob.UploadAsync(BinaryData.FromString(csv.ToString()), new BlobUploadOptions
        {
          Conditions = new BlobRequestConditions { IfMatch = download.Details.ETag }
        }, cancellationToken);
        return true;
      }
      catch (RequestFailedException ex) when (ex.ErrorCode == BlobErrorCode.ConditionNotMet)
      {
        // Reapply this edit to the latest CSV if another writer won the race.
      }
    }

    return false;
  }

  private List<User> ParseUsers(string csv, bool isTeacher, bool validateUpload = false)
  {
    using var reader = new StringReader(csv);
    using var csvReader = CsvReader.Create(reader, CreateCsvReaderOptions(validateUpload));
    var records = new List<User>();
    var file = isTeacher ? "teachers.csv" : "students.csv";
    csvReader.ReadHeader();
    if (validateUpload)
    {
      if (!csvReader.TryGetFieldIndex("Id", out _) || !csvReader.TryGetFieldIndex("Email", out _) || !csvReader.TryGetFieldIndex("Classes", out _))
        throw new InvalidDataException($"{file} must contain Id, Email and Classes columns.");
      if (csvReader.Headers.Distinct(StringComparer.OrdinalIgnoreCase).Count() != csvReader.Headers.Count)
        throw new InvalidDataException($"{file} contains duplicate column names.");
    }

    while (csvReader.Read())
    {
      var email = (GetCsvField(csvReader, "Email") ?? string.Empty).Trim().ToLowerInvariant();
      if (email.Length == 0) continue;
      if (!int.TryParse(GetCsvField(csvReader, "Id"), out var id))
      {
        if (validateUpload) throw new InvalidDataException($"{file} requires an integer Id on row {csvReader.RowNumber}.");
        continue;
      }

      var classes = GetCsvField(csvReader, "Classes").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(o => o.Length > 0)
        .Distinct(StringComparer.OrdinalIgnoreCase).Order().ToList();
      var tutorGroup = isTeacher ? null : (GetCsvField(csvReader, "TutorGroup") ?? string.Empty).Trim();
      var pupilPremium = !isTeacher && bool.TryParse(GetCsvField(csvReader, "PupilPremium"), out var parsedPupilPremium) && parsedPupilPremium;

      records.Add(new User
      {
        Id = id,
        Email = email,
        FirstName = (GetCsvField(csvReader, "FirstName") ?? string.Empty).Trim(),
        LastName = (GetCsvField(csvReader, "LastName") ?? string.Empty).Trim(),
        TutorGroup = isTeacher ? GetTeacherTutorGroup(classes) : tutorGroup,
        Classes = classes,
        IsTeacher = isTeacher,
        PupilPremium = pupilPremium,
        IsAdmin = isTeacher && _adminEmails.Contains(email)
      });
    }

    return records.OrderBy(o => o.LastName).ThenBy(o => o.FirstName).ToList();
  }

  private static string GetTeacherTutorGroup(IEnumerable<string> classes)
  {
    var tutorClass = classes.FirstOrDefault(o => o.Contains("/Tu", StringComparison.OrdinalIgnoreCase));
    if (string.IsNullOrWhiteSpace(tutorClass)) return string.Empty;

    var suffixIndex = tutorClass.IndexOf("/Tu", StringComparison.OrdinalIgnoreCase);
    return tutorClass[..suffixIndex].Trim();
  }

  private static List<Holiday> ParseHolidays(string csv)
  {
    using var reader = new StringReader(csv);
    using var csvReader = CsvReader.Create(reader, CreateCsvReaderOptions());
    var records = new List<Holiday>();
    csvReader.ReadHeader();
    while (csvReader.Read())
    {
      if (!DateOnly.TryParseExact(GetCsvField(csvReader, "Start"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
        || !DateOnly.TryParseExact(GetCsvField(csvReader, "End"), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var end)
        || end < start) continue;

      records.Add(new Holiday
      {
        Start = start,
        End = end
      });
    }

    return records.OrderBy(o => o.Start).ToList();
  }

  private static HashSet<int> ParseExemptions(string csv)
  {
    csv = csv.TrimStart('\uFEFF');
    if (string.IsNullOrWhiteSpace(csv)) return [];

    using var reader = new StringReader(csv.Trim());
    using var csvReader = CsvReader.Create(reader, CreateCsvReaderOptions());
    var records = new HashSet<int>();

    csvReader.ReadHeader();
    while (csvReader.Read())
    {
      if (!int.TryParse(GetCsvField(csvReader, "UserId"), out var userId)) continue;
      records.Add(userId);
    }

    return records;
  }

  private static HashSet<string> ParseEmailList(string csv)
  {
    if (string.IsNullOrWhiteSpace(csv)) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    using var reader = new StringReader(csv.Trim());
    using var csvReader = CsvReader.Create(reader, CreateCsvReaderOptions());
    var records = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    csvReader.ReadHeader();
    while (csvReader.Read())
    {
      var email = (GetCsvField(csvReader, "Email") ?? string.Empty).Trim().ToLowerInvariant();
      if (email.Length == 0) continue;
      records.Add(email);
    }

    return records;
  }

  private static List<ChecklistItemConfig> ParseChecklistItems(string json)
  {
    try
    {
      var items = JsonSerializer.Deserialize<List<ChecklistItemConfig>>(json, JsonDefaults.CamelCase) ?? throw new InvalidOperationException("checklist.json is invalid.");
      var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var item in items)
      {
        if (string.IsNullOrWhiteSpace(item?.Id) || string.IsNullOrWhiteSpace(item.Title))
        {
          throw new InvalidOperationException("checklist.json contains an item without a valid id/title.");
        }

        item.Id = item.Id.Trim();
        item.Title = item.Title.Trim();
        if (!item.Id.All(ch => char.IsLetterOrDigit(ch) || ch is '-' or '_'))
        {
          throw new InvalidOperationException($"checklist.json contains an invalid id '{item.Id}'. Checklist ids may only contain letters, numbers, hyphens, and underscores.");
        }

        if (!ids.Add(item.Id))
        {
          throw new InvalidOperationException($"checklist.json contains a duplicate id '{item.Id}'.");
        }
      }

      return items;
    }
    catch (JsonException ex)
    {
      throw new InvalidOperationException("checklist.json is invalid.", ex);
    }
  }

  private static string GetCsvField(CsvReader reader, string name) =>
    reader.TryGetFieldIndex(name, out var index) && index < reader.FieldCount ? reader.GetString(index) : null;

  private static CsvReaderOptions CreateCsvReaderOptions(bool validateUpload = false)
  {
    return new CsvReaderOptions
    {
      Separator = ',',
      HasHeader = true,
      TrimWhitespace = true,
      WhitespaceCharacters = " ",
      MalformedData = CsvMalformedDataHandling.Throw,
      FieldCountMismatch = validateUpload ? CsvFieldCountHandling.Throw : CsvFieldCountHandling.Allow,
      SkipEmptyLines = true,
      FormatProvider = CultureInfo.InvariantCulture
    };
  }

}
