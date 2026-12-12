using Azure;
using Azure.Core;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class MemoryResponse(int status = 200) : Response
{
  public override int Status => status;
  public override string ReasonPhrase => string.Empty;
  public override Stream ContentStream { get; set; }
  public override string ClientRequestId { get; set; }
  public override void Dispose() { }
  protected override bool ContainsHeader(string name) => false;
  protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];

  protected override bool TryGetHeader(string name, out string value)
  {
    value = null;
    return false;
  }

  protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values)
  {
    values = [];
    return false;
  }

  internal static AsyncPageable<T> Pages<T>(IEnumerable<T> values, CancellationToken token) where T : notnull
  {
    token.ThrowIfCancellationRequested();
    return AsyncPageable<T>.FromPages([Page<T>.FromValues([.. values], null, new MemoryResponse())]);
  }
}
