using Azure.Data.Tables;
using Azure.Storage.Blobs;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class TestStorage
{
  public BlobServiceClient Blobs { get; } = new MemoryBlobService();
  public TableServiceClient Tables { get; } = new MemoryTableService();

  public async Task AddAssignmentAsync(string dueDate, string key, int questionCount)
  {
    var token = TestContext.Current.CancellationToken;
    await Tables.GetTableClient("assignments").AddEntityAsync(new AssignmentEntity
    {
      PartitionKey = dueDate, RowKey = key, Length = questionCount
    }, token);
    for (var i = 0; i < questionCount; i++)
    {
      await Tables.GetTableClient("questions").AddEntityAsync(new AssignmentQuestionEntity
      {
        PartitionKey = dueDate, RowKey = $"{key}_{i:D3}", UnitId = "algebra", UnitTitle = "Algebra",
        Question = $"Question {i + 1}", CorrectAnswer = "Correct", IncorrectAnswer1 = "First distractor",
        IncorrectAnswer2 = "Second distractor", IncorrectAnswer3 = "Third distractor"
      }, token);
    }
  }

  public async Task<ConfigService> LoadConfigAsync(string teachers = null, string students = null,
    string exemptions = null, string holidays = null, string checklist = null, string seniorLeaders = null,
    string adminEmails = "admin@example.test")
  {
    const string usersHeader = "Id,Email,FirstName,LastName,Classes,TutorGroup,PupilPremium";
    var config = new ConfigService(new AppOptions { AdminEmails = adminEmails }, Blobs);
    await config.UpdateDataFileAsync("teachers.csv", teachers ?? usersHeader);
    await config.UpdateDataFileAsync("students.csv", students ?? usersHeader);
    await config.UpdateDataFileAsync("exemptions.csv", exemptions ?? "UserId");
    await config.UpdateDataFileAsync("holidays.csv", holidays ?? "Start,End");
    await config.UpdateDataFileAsync("checklist.json", checklist ?? "[]");
    await config.UpdateDataFileAsync("seniorleaders.csv", seniorLeaders ?? "Email");
    await config.UpdateDataFileAsync("school-logo.png", "logo");
    await config.UpdateDataFileAsync("school-logo-navbar.png", "navbar");
    await config.LoadAsync();
    return config;
  }
}
