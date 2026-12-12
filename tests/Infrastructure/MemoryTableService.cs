using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text.RegularExpressions;
using Azure;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;

namespace CurriculumPortal.Tests.Infrastructure;

internal sealed partial class MemoryTableService : TableServiceClient
{
  private readonly ConcurrentDictionary<string, Table> _tables = new(StringComparer.Ordinal);

  public override TableClient GetTableClient(string tableName) => _tables.GetOrAdd(tableName, name => new Table(name));

  public void BeforeNextWrite(string table, Func<Task> write) => ((Table)GetTableClient(table)).BeforeWrite = write;

  public override AsyncPageable<TableItem> QueryAsync(string filter, int? maxPerPage, CancellationToken cancellationToken) =>
    MemoryResponse.Pages(_tables.Values.Where(table => table.Created).OrderBy(table => table.Name, StringComparer.Ordinal)
      .Select(table => new TableItem(table.Name)), cancellationToken);

  private sealed partial class Table(string name) : TableClient
  {
    private readonly Lock _lock = new();
    private Dictionary<(string, string), TableEntity> _rows = [];
    private long _version;
    public Func<Task> BeforeWrite;
    public override string Name => name;
    public bool Created { get; private set; }

    public override Task<Response<TableItem>> CreateIfNotExistsAsync(CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      Created = true;
      return Task.FromResult(Response.FromValue(new TableItem(name), new MemoryResponse(201)));
    }

    public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(string partitionKey, string rowKey,
      IEnumerable<string> select, CancellationToken cancellationToken)
    {
      cancellationToken.ThrowIfCancellationRequested();
      lock (_lock)
      {
        return Task.FromResult<NullableResponse<T>>(_rows.TryGetValue((partitionKey, rowKey), out var row)
          ? Response.FromValue(Read<T>(row, select), new MemoryResponse()) : new MissingEntity<T>());
      }
    }

    public override async Task<Response<T>> GetEntityAsync<T>(string partitionKey, string rowKey,
      IEnumerable<string> select, CancellationToken cancellationToken)
    {
      var response = await GetEntityIfExistsAsync<T>(partitionKey, rowKey, select, cancellationToken);
      if (!response.HasValue) throw new RequestFailedException(404, "Entity not found");
      return (Response<T>)response;
    }

    public override AsyncPageable<T> QueryAsync<T>(Expression<Func<T, bool>> filter, int? maxPerPage,
      IEnumerable<string> select, CancellationToken cancellationToken) =>
      QueryAsync<T>(CreateQueryFilter(filter), maxPerPage, select, cancellationToken);

    public override AsyncPageable<T> QueryAsync<T>(string filter, int? maxPerPage, IEnumerable<string> select, CancellationToken cancellationToken)
    {
      var predicate = KeyFilter(filter);
      lock (_lock)
      {
        return MemoryResponse.Pages(_rows.Values.Where(predicate).OrderBy(row => row.PartitionKey, StringComparer.Ordinal)
          .ThenBy(row => row.RowKey, StringComparer.Ordinal).Select(row => Read<T>(row, select)), cancellationToken);
      }
    }

    // Only the conjunctions of key comparisons issued by the portal are supported.
    private static Func<TableEntity, bool> KeyFilter(string filter)
    {
      if (string.IsNullOrEmpty(filter)) return _ => true;
      var comparisons = new List<Func<TableEntity, bool>>();
      var offset = 0;
      foreach (Match match in FilterTermRegex.Matches(filter))
      {
        var property = match.Groups[1].Value;
        var operation = match.Groups[2].Value;
        var value = match.Groups[3].Value.Replace("''", "'", StringComparison.Ordinal);
        comparisons.Add(row =>
        {
          var result = string.CompareOrdinal(property == "PartitionKey" ? row.PartitionKey : row.RowKey, value);
          return operation switch { "eq" => result == 0, "ge" => result >= 0, "le" => result <= 0, "lt" => result < 0, "gt" => result > 0, _ => false };
        });
        offset += match.Length;
      }
      if (offset != filter.Length) throw new NotSupportedException($"Unsupported test storage filter: {filter}");
      return row => comparisons.All(matches => matches(row));
    }

    public override Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken) =>
      Write(new TableTransactionAction(TableTransactionActionType.Add, entity), cancellationToken);

    public override Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch, TableUpdateMode mode, CancellationToken cancellationToken) =>
      Write(new TableTransactionAction(mode == TableUpdateMode.Replace ? TableTransactionActionType.UpdateReplace : TableTransactionActionType.UpdateMerge, entity, ifMatch), cancellationToken);

    public override Task<Response> UpsertEntityAsync<T>(T entity, TableUpdateMode mode, CancellationToken cancellationToken) =>
      Write(new TableTransactionAction(mode == TableUpdateMode.Replace ? TableTransactionActionType.UpsertReplace : TableTransactionActionType.UpsertMerge, entity), cancellationToken);

    public override Task<Response> DeleteEntityAsync(string partitionKey, string rowKey, ETag ifMatch, CancellationToken cancellationToken) =>
      Write(new TableTransactionAction(TableTransactionActionType.Delete, new TableEntity(partitionKey, rowKey), ifMatch), cancellationToken);

    private async Task BeforeWriteAsync(CancellationToken token)
    {
      token.ThrowIfCancellationRequested();
      var competingWrite = Interlocked.Exchange(ref BeforeWrite, null);
      if (competingWrite is not null) await competingWrite();
    }

    private async Task<Response> Write(TableTransactionAction action, CancellationToken token)
    {
      await BeforeWriteAsync(token);
      lock (_lock)
        Apply(_rows, action);
      return new MemoryResponse(204);
    }

    public override async Task<Response<IReadOnlyList<Response>>> SubmitTransactionAsync(IEnumerable<TableTransactionAction> transactionActions, CancellationToken cancellationToken)
    {
      await BeforeWriteAsync(cancellationToken);
      lock (_lock)
      {
        var changes = new Dictionary<(string, string), TableEntity>(_rows);
        var responses = new List<Response>();
        var keys = new HashSet<string>(StringComparer.Ordinal);
        string partition = null;
        foreach (var action in transactionActions)
        {
          partition ??= action.Entity.PartitionKey;
          if (partition != action.Entity.PartitionKey || !keys.Add(action.Entity.RowKey) || keys.Count > 100)
            throw new RequestFailedException(400, "Invalid table transaction");
          Apply(changes, action);
          responses.Add(new MemoryResponse(204));
        }
        _rows = changes;
        return Response.FromValue<IReadOnlyList<Response>>(responses, new MemoryResponse(202));
      }
    }

    private void Apply(Dictionary<(string, string), TableEntity> rows, TableTransactionAction action)
    {
      var source = action.Entity;
      var key = (source.PartitionKey, source.RowKey);
      rows.TryGetValue(key, out var previous);
      var operation = action.ActionType;
      if (operation == TableTransactionActionType.Add && previous != null) throw new RequestFailedException(409, "Entity already exists", "EntityAlreadyExists", null);
      if ((operation is TableTransactionActionType.UpdateMerge or TableTransactionActionType.UpdateReplace) && previous == null)
        throw new RequestFailedException(404, "Entity not found");
      if (previous != null && action.ETag != default && action.ETag != ETag.All && action.ETag != previous.ETag)
        throw new RequestFailedException(412, "Entity version changed");
      if (operation == TableTransactionActionType.Delete)
      {
        rows.Remove(key);
        return;
      }

      var merge = operation is TableTransactionActionType.UpsertMerge or TableTransactionActionType.UpdateMerge;
      var row = merge && previous != null ? [with(previous.ToDictionary())] : new TableEntity(key.PartitionKey, key.RowKey);
      var fields = source is TableEntity dynamicEntity ? dynamicEntity.AsEnumerable() :
        StoredProperties(source.GetType()).Select(property => KeyValuePair.Create(property.Name, property.GetValue(source)));
      foreach (var (field, value) in fields)
      {
        if (value != null && field is not ("ETag" or "odata.etag" or "Timestamp"))
          row[field] = value;
      }

      row.Timestamp = DateTimeOffset.UnixEpoch.AddTicks(++_version);
      row.ETag = new ETag($"\"{_version}\"");
      rows[key] = row;
      Created = true;
    }

    private static IEnumerable<PropertyInfo> StoredProperties(Type type) => type.GetProperties()
      .Where(property => property.SetMethod?.IsPublic == true && !property.IsDefined(typeof(IgnoreDataMemberAttribute)));

    private static T Read<T>(TableEntity row, IEnumerable<string> select) where T : class, ITableEntity
    {
      var fields = row.Where(pair => select == null || pair.Key is "PartitionKey" or "RowKey" or "Timestamp" or "odata.etag" || select.Contains(pair.Key)).ToDictionary();
      if (typeof(T) == typeof(TableEntity)) return (T)(object)new TableEntity(fields);
      var entity = Activator.CreateInstance<T>();
      foreach (var property in StoredProperties(typeof(T)))
        if (fields.TryGetValue(property.Name, out var value)) property.SetValue(entity, value);
      entity.ETag = row.ETag;
      return entity;
    }

    private sealed class MissingEntity<T> : NullableResponse<T>
    {
      public override bool HasValue => false;
      public override T Value => throw new InvalidOperationException("Entity not found");
      public override Response GetRawResponse() => new MemoryResponse(404);
    }

    [GeneratedRegex(@"\G(?: and )?(PartitionKey|RowKey) (eq|ge|le|lt|gt) '((?:[^']|'')*)'")]
    private static partial Regex FilterTermRegex { get; }
  }
}
