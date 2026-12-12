using CurriculumPortal.Tests.Infrastructure;

namespace CurriculumPortal.Tests.Integration.CompletionEmails;

[Trait("Category", "Integration")]
[Trait("Infrastructure", "InProcess")]
[Trait("Feature", "CompletionEmails")]
public class MailServiceTests
{
  [Fact]
  public async Task Send_InlineImageAndCopies_MapsAttachmentAndRecipientsToGraph()
  {
    using var graph = new MailGraph();
    var email = new Email
    {
      To = ["teacher@example.test"], Bcc = ["audit@example.test"], Important = true,
      Attachments = [null, new() { Name = "chart.png", ContentType = "image/png", ContentBytes = [1, 2, 3], IsInline = true, ContentId = "chart" }]
    };

    await graph.Mail.SendAsync([email], TestContext.Current.CancellationToken);

    var message = Assert.Single(graph.Messages);
    Assert.Equal("high", message.GetProperty("importance").GetString());
    var bcc = Assert.Single(message.GetProperty("bccRecipients").EnumerateArray());
    Assert.Equal("audit@example.test", bcc.GetProperty("emailAddress").GetProperty("address").GetString());
    var attachment = Assert.Single(message.GetProperty("attachments").EnumerateArray());
    Assert.Equal("chart.png", attachment.GetProperty("name").GetString());
    Assert.Equal("image/png", attachment.GetProperty("contentType").GetString());
    Assert.Equal("chart", attachment.GetProperty("contentId").GetString());
    Assert.True(attachment.GetProperty("isInline").GetBoolean());
    Assert.Equal("AQID", attachment.GetProperty("contentBytes").GetString());
  }

  [Fact]
  public async Task Send_UnauthenticatedAccount_ReportsEveryFailedRecipientGroup()
  {
    using var auth = new ServiceAccountAuthService(new(), new TestStorage().Blobs);
    var service = new MailService(auth);
    var emails = new List<Email>
    {
      new() { To = ["tutor@example.test", "deputy@example.test"], Subject = "Tutor completion" },
      new() { To = ["teacher@example.test"], Subject = "Class completion" }
    };

    var error = await Assert.ThrowsAsync<AggregateException>(() => service.SendAsync(emails, TestContext.Current.CancellationToken));

    Assert.Equal(["Failed to send email to tutor@example.test, deputy@example.test.", "Failed to send email to teacher@example.test."],
      error.InnerExceptions.Select(exception => exception.Message));
    Assert.All(error.InnerExceptions, exception => Assert.Contains("not authenticated", exception.GetBaseException().Message));
  }

  [Fact]
  public async Task Send_CancelledBatch_StopsBeforeSending()
  {
    using var auth = new ServiceAccountAuthService(new(), new TestStorage().Blobs);
    var service = new MailService(auth);

    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.SendAsync([new Email()], new CancellationToken(canceled: true)));
  }
}
