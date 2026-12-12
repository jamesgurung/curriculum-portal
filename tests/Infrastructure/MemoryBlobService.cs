using System.Collections.Concurrent;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed class MemoryBlobService : BlobServiceClient
{
  private readonly ConcurrentDictionary<string, Container> _containers = new(StringComparer.Ordinal);

  public override BlobContainerClient GetBlobContainerClient(string blobContainerName) =>
    _containers.GetOrAdd(blobContainerName, name => new Container(name));

  public override AsyncPageable<BlobContainerItem> GetBlobContainersAsync(BlobContainerTraits traits,
    BlobContainerStates states, string prefix, CancellationToken cancellationToken) =>
    MemoryResponse.Pages(_containers.Values.Where(container => container.Created && container.Name.StartsWith(prefix ?? "", StringComparison.Ordinal))
      .OrderBy(container => container.Name, StringComparer.Ordinal)
      .Select(container => BlobsModelFactory.BlobContainerItem(container.Name, BlobsModelFactory.BlobContainerProperties(DateTimeOffset.UnixEpoch, default))), cancellationToken);

  private sealed class Container(string name) : BlobContainerClient
  {
    private readonly ConcurrentDictionary<string, Blob> _blobs = new(StringComparer.Ordinal);
    private PublicAccessType _access;
    public override string Name => name;
    public bool Created { get; set; }

    public override BlobClient GetBlobClient(string blobName) => _blobs.GetOrAdd(blobName, key => new Blob(this, key));

    public override AsyncPageable<BlobItem> GetBlobsAsync(GetBlobsOptions options, CancellationToken cancellationToken) =>
      MemoryResponse.Pages(_blobs.Values.Where(blob => blob.ExistsInStore && blob.Name.StartsWith(options?.Prefix ?? "", StringComparison.Ordinal))
        .OrderBy(blob => blob.Name, StringComparer.Ordinal).Select(blob => BlobsModelFactory.BlobItem(name: blob.Name)), cancellationToken);

    public override Task<Response<BlobContainerInfo>> CreateIfNotExistsAsync(PublicAccessType publicAccessType,
      IDictionary<string, string> metadata, BlobContainerEncryptionScopeOptions encryptionScopeOptions, CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      if (!Created) _access = publicAccessType;
      Created = true;
      return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobContainerInfo(default, DateTimeOffset.UnixEpoch), new MemoryResponse(201)));
    }

    public override Task<Response<BlobContainerAccessPolicy>> GetAccessPolicyAsync(BlobRequestConditions conditions, CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobContainerAccessPolicy(_access, default, DateTimeOffset.UnixEpoch, []), new MemoryResponse()));
    }
  }

  private sealed class Blob(Container container, string name) : BlobClient
  {
    private readonly Lock _lock = new();
    private BinaryData _content;
    private int _version;
    private string _contentType;
    private string _cacheControl;
    private ETag Version => new($"\"{_version}\"");
    public bool ExistsInStore => Volatile.Read(ref _content) != null;
    public override string Name => name;
    public override Uri Uri => new($"https://storage.example.test/{container.Name}/{name}");

    public override Task<Response<bool>> ExistsAsync(CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      return Task.FromResult(Response.FromValue(ExistsInStore, new MemoryResponse()));
    }

    public override Task<Response<BlobDownloadResult>> DownloadContentAsync(CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      lock (_lock)
      {
        if (_content == null)
          throw new RequestFailedException(404, "Blob not found", "BlobNotFound", null);
        var details = BlobsModelFactory.BlobDownloadDetails(eTag: Version, contentLength: _content.ToMemory().Length,
          contentType: _contentType, cacheControl: _cacheControl);
        return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobDownloadResult(_content, details), new MemoryResponse()));
      }
    }

    public override async Task<Response> DownloadToAsync(Stream destination, CancellationToken cancellationToken)
    {
      var download = await DownloadContentAsync(cancellationToken);
      await destination.WriteAsync(download.Value.Content.ToMemory(), cancellationToken);
      return download.GetRawResponse();
    }

    public override Task<Response<BlobContentInfo>> UploadAsync(BinaryData content) => UploadAsync(content, false, default);

    public override Task<Response<BlobContentInfo>> UploadAsync(BinaryData content, bool overwrite, CancellationToken cancellationToken) =>
      UploadAsync(content, overwrite ? null : new BlobUploadOptions { Conditions = new() { IfNoneMatch = ETag.All } }, cancellationToken);

    public override async Task<Response<BlobContentInfo>> UploadAsync(Stream content, bool overwrite, CancellationToken cancellationToken) =>
      await UploadAsync(await BinaryData.FromStreamAsync(content, cancellationToken), overwrite, cancellationToken);

    public override async Task<Response<BlobContentInfo>> UploadAsync(Stream content, BlobUploadOptions options, CancellationToken cancellationToken) =>
      await UploadAsync(await BinaryData.FromStreamAsync(content, cancellationToken), options, cancellationToken);

    public override Task<Response<BlobContentInfo>> UploadAsync(BinaryData content, BlobUploadOptions options, CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      lock (_lock)
      {
        if (options?.Conditions?.IfNoneMatch == ETag.All && _content != null)
          throw new RequestFailedException(409, "Blob already exists", "BlobAlreadyExists", null);
        if (options?.Conditions?.IfMatch is ETag match && (match != Version || _content == null))
          throw new RequestFailedException(412, "Blob version changed", "ConditionNotMet", null);
        _version++;
        _content = BinaryData.FromBytes(content.ToArray());
        _contentType = options?.HttpHeaders?.ContentType;
        _cacheControl = options?.HttpHeaders?.CacheControl;
        container.Created = true;
        return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobContentInfo(eTag: Version), new MemoryResponse(201)));
      }
    }

    public override Task<Response<bool>> DeleteIfExistsAsync(DeleteSnapshotsOption snapshotsOption, BlobRequestConditions conditions, CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      lock (_lock)
      {
        var existed = _content != null;
        _content = null;
        return Task.FromResult(Response.FromValue(existed, new MemoryResponse(existed ? 202 : 404)));
      }
    }
  }
}
