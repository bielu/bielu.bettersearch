using Bielu.BetterSearch.Abstractions.Configuration;
using Bielu.BetterSearch.Abstractions.Models;
using Bielu.BetterSearch.Abstractions.Services;
using Bielu.BetterSearch.ElasticSearch.Configuration;
using Bielu.BetterSearch.Services;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Bulk;
using Elastic.Clients.Elasticsearch.IndexManagement;
using Elastic.Clients.Elasticsearch.Mapping;
using Elastic.Clients.Elasticsearch.QueryDsl;
using FluentResults;
using Microsoft.Extensions.Logging;
using ExistsRequest = Elastic.Clients.Elasticsearch.IndexManagement.ExistsRequest;
using Result = FluentResults.Result;

namespace Bielu.BetterSearch.ElasticSearch.Services;

internal sealed partial class ElasticSearchIndexingProviderAsync(
    IClientFactoryAsync<ElasticsearchClient> clientFactory,
    ILogger<ElasticSearchIndexingProviderAsync> logger,
    IElasticSearchClientSettingsManager settingsManager) : IIndexingProviderAsync, IIndexLifecycleProviderAsync
{
    public async Task<Result> IndexDocumentAsync(SearchDocument document, CancellationToken cancellationToken = default)
    {
        // PUT index/_doc/.. would be resolved to PUT index/, so such an id goes in the body of a bulk request.
        if (DocumentIds.IsDotSegment(document.Id))
        {
            return (await IndexMultipleDocumentsAsync([document], cancellationToken).ConfigureAwait(false)).ToResult();
        }

        return await clientFactory.TryWithClientAsync(document.Index, async client =>
        {
            var request = new IndexRequest<SearchDocument>(StoredFields.WithDatesAsText(document), Name(document.Index), document.Id) { Refresh = WaitFor(document.Index) };
            var indexResult = await client.IndexAsync(request, cancellationToken).ConfigureAwait(false);
            return indexResult.IsSuccess() ? Result.Ok() : Result.Fail(new Error(indexResult.DebugInformation));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<int>> IndexMultipleDocumentsAsync(IEnumerable<SearchDocument> documents,
        CancellationToken cancellationToken = default)
    {
        var searchDocuments = documents.ToList();
        var results = new List<Result<int>>();
        foreach (var indexGroup in searchDocuments.GroupBy(x => x.Index))
        {
            var group = indexGroup.ToList();
            results.Add(await clientFactory.TryWithClientAsync(indexGroup.Key, client =>
                BulkBatches.IndexAsync(indexGroup.Key, group, settingsManager.GetConnectionSettings(indexGroup.Key).BulkBatchSize,
                    ElasticSearchOptions.ElasticSearchOptionsKey, async batch =>
                    {
                        var request = new BulkRequest(Name(indexGroup.Key))
                        {
                            Operations = new BulkOperationsCollection(batch.Select(document =>
                                new BulkIndexOperation<SearchDocument>(StoredFields.WithDatesAsText(document)) { Id = document.Id })),
                            Refresh = WaitFor(indexGroup.Key),
                        };
                        var response = await client.BulkAsync(request, cancellationToken).ConfigureAwait(false);
                        // A request rejected as a whole, such as a 403, has no items.
                        if (response.Items is null || response.Items.Count != batch.Length)
                        {
                            return BulkBatches.Outcome.Failed(RequestFailed(ElasticSearchFailures.Describe("bulk index", response), response.ApiCallDetails?.OriginalException));
                        }

                        // Elasticsearch applies each item on its own, so the documents it accepted stay stored.
                        var failed = response.Items.Where(item => item.Error is not null || item.Status is < 200 or >= 300).ToList();
                        return BulkBatches.Outcome.Items(failed.Select(item => item.Id ?? "(unknown)").ToList(),
                            failed.Count == 0 ? null : failed[0].Error?.Reason ?? $"status {failed[0].Status}");
                    }), cancellationToken).ConfigureAwait(false));
        }

        var merged = results.Merge();
        return merged.IsSuccess ? Result.Ok(merged.Value.Sum()) : Result.Fail<int>(merged.Errors);
    }

    public async Task<Result> RemoveDocumentAsync(string id, string index, CancellationToken cancellationToken = default)
    {
        // DELETE index/_doc/.. would be resolved to DELETE index/, which deletes the index, so such an id goes in the
        // body of a bulk delete. A missing document removes nothing and succeeds there too.
        if (DocumentIds.IsDotSegment(id))
        {
            return (await RemoveDocumentsAsync(index, [id], cancellationToken).ConfigureAwait(false)).ToResult();
        }

        return await clientFactory.TryWithClientAsync(index, async client =>
        {
            var indexResult = await client.DeleteAsync(new DeleteRequest(Name(index), id) { Refresh = WaitFor(index) }, cancellationToken).ConfigureAwait(false);
            // Deletes are idempotent: a document that is not there is already gone. A missing index is still a failure,
            // and Elasticsearch reports it with an error rather than a not_found result.
            var removed = indexResult.ElasticsearchServerError is null
                && (indexResult.IsSuccess() || indexResult.Result == Elastic.Clients.Elasticsearch.Result.NotFound);
            return removed ? Result.Ok() : Result.Fail(new Error(indexResult.DebugInformation));
        }, cancellationToken).ConfigureAwait(false);
    }

    public async Task<Result<int>> RemoveDocumentsAsync(string index, IEnumerable<string> ids,
        CancellationToken cancellationToken = default)
    {
        var distinctIds = DocumentIds.Distinct(ids);
        if (distinctIds.IsFailed || distinctIds.Value.Count == 0)
        {
            return distinctIds.IsFailed ? distinctIds.ToResult<int>() : Result.Ok(0);
        }

        return await clientFactory.TryWithClientAsync(index, async client =>
        {
            var request = new BulkRequest(Name(index))
            {
                Operations = new BulkOperationsCollection(distinctIds.Value.Select(id => new BulkDeleteOperation(id))),
                Refresh = WaitFor(index),
            };
            var response = await client.BulkAsync(request, cancellationToken).ConfigureAwait(false);
            // A request rejected as a whole, such as a 403, has no items.
            if (response.Items is null || response.Items.Count != distinctIds.Value.Count)
            {
                return Result.Fail<int>(RequestFailed(ElasticSearchFailures.Describe("bulk delete", response), response.ApiCallDetails?.OriginalException));
            }

            // As in RemoveDocumentAsync, a not_found item without an error is already gone. A missing index is an
            // error on each item.
            var removed = response.Items.Count(item => item.Error is null && item.Result == "deleted");
            var failed = response.Items.Where(item => item.Error is not null || (item.Status is < 200 or >= 300 && item.Result != "not_found")).ToList();
            if (failed.Count > 0)
            {
                return Result.Fail<int>(DocumentIds.FailedError(index, removed, distinctIds.Value.Count,
                    failed.Select(item => item.Id ?? "(unknown)").ToList(), failed[0].Error?.Reason ?? $"status {failed[0].Status}"));
            }

            return Result.Ok(removed);
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<Result<long?>> RemoveAllDocumentsAsync(DeleteAllDocumentsRequest index,
        CancellationToken cancellationToken = default) =>
        clientFactory.TryWithClientAsync<long?>(index.IndexName, async client =>
        {
            // Delete by query selects only the documents that are searchable when it starts, so refresh first to
            // include every acknowledged write, whatever the write visibility.
            var refreshed = await client.Indices.RefreshAsync(new RefreshRequest(Indices.Index(Name(index.IndexName))), cancellationToken).ConfigureAwait(false);
            if (!refreshed.IsSuccess())
            {
                return Result.Fail<long?>(RequestFailed(ElasticSearchFailures.Describe($"refresh of index {index.IndexName} before removing all documents", refreshed), refreshed.ApiCallDetails?.OriginalException));
            }

            if (refreshed.Shards?.Failed > 0)
            {
                return Result.Fail<long?>(RefreshShardsFailed(index.IndexName, refreshed.Shards.Failed, refreshed.Shards.Total));
            }

            var request = new DeleteByQueryRequest(Indices.Index(Name(index.IndexName)));
            request.Query = new MatchAllQuery();
            // Delete by query can't wait for a refresh, so it refreshes the index itself.
            request.Refresh = WaitsUntilSearchable(index.IndexName) ? true : null;
            var indexResult = await client.DeleteByQueryAsync(request, cancellationToken).ConfigureAwait(false);
            return indexResult.IsSuccess() ? Result.Ok(indexResult.Deleted) : Result.Fail(new Error(indexResult.DebugInformation));
        }, cancellationToken);

    /// <summary>
    /// Creates the index with its configured mappings when it is missing. When it exists, adds the configured mappings
    /// to it, which fails when one conflicts with how the field is already mapped. <c>true</c> whenever the index exists
    /// afterwards, whether it already existed, this call created it, or another caller created it first.
    /// </summary>
    public async Task<Result<bool>> EnsureIndexExistsAsync(string index, CancellationToken cancellationToken = default)
    {
        var exist = await IndexExistsAsync(index, cancellationToken).ConfigureAwait(false);
        // A failed check, such as a 401 or 5xx, is returned as it is rather than hidden behind a create attempt.
        if (exist.IsFailed)
        {
            return exist;
        }

        if (!exist.Value)
        {
            var created = await CreateIndexAsync(index, cancellationToken).ConfigureAwait(false);
            if (created.IsFailed)
            {
                return created;
            }

            // Ok(true) means this call created the index with the mappings. Ok(false) means another caller
            // created it in between, perhaps without them, so they still have to be added.
            if (created.Value)
            {
                return Result.Ok(true);
            }
        }

        // The index exists either way; only a failure to add the mappings is a failure.
        var mapped = await PutMappingsAsync(index, cancellationToken).ConfigureAwait(false);
        return mapped.IsFailed ? mapped : Result.Ok(true);
    }

    private Task<Result<bool>> PutMappingsAsync(string index, CancellationToken cancellationToken) =>
        clientFactory.TryWithClientAsync(index, async client =>
        {
            var properties = ElasticSearchMappings.Create(settingsManager.GetConnectionSettings(index).Mappings);
            if (properties is null)
            {
                return Result.Ok(false);
            }

            var response = await client.Indices.PutMappingAsync(new PutMappingRequest(Indices.Index(Name(index))) { Properties = properties }, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccess())
            {
                return Result.Fail<bool>(RequestFailed(ElasticSearchFailures.Describe($"adding the configured mappings to index {index}", response), response.ApiCallDetails?.OriginalException));
            }

            // A 200 with acknowledged false means the cluster took the mappings but did not confirm them in time.
            return response.Acknowledged
                ? Result.Ok(true)
                : Result.Fail<bool>(NotAcknowledged(index));
        }, cancellationToken);

    /// <summary>
    /// Deletes the index. When the name is an alias, such as after a rebuild, deletes the indexes it points at, and so
    /// the alias with them.
    /// </summary>
    public Task<Result<bool>> DeleteIndexAsync(string index, CancellationToken cancellationToken = default) =>
        clientFactory.TryWithClientAsync(index, async client =>
        {
            var name = Name(index);
            var aliased = await AliasedIndexesAsync(client, name, cancellationToken).ConfigureAwait(false);
            if (aliased.IsFailed)
            {
                return aliased.ToResult<bool>();
            }

            var targets = aliased.Value.Count > 0 ? Indices.Parse(string.Join(",", aliased.Value)) : Indices.Index(name);
            var indexResult = await client.Indices.DeleteAsync(new DeleteIndexRequest(targets), cancellationToken).ConfigureAwait(false);
            // The client reports a cancelled request as a response with no status code; the caller cancelled, so say that instead.
            cancellationToken.ThrowIfCancellationRequested();
            return indexResult.IsSuccess() ? Result.Ok(true) : Result.Fail<bool>(new Error(indexResult.DebugInformation));
        }, cancellationToken);

    public Task<Result<bool>> IndexExistsAsync(string index, CancellationToken cancellationToken = default) =>
        clientFactory.TryWithClientAsync(index, async client =>
        {
            var result = await client.Indices.ExistsAsync(new ExistsRequest(Indices.Index(Name(index))), cancellationToken).ConfigureAwait(false);
            // Only 200 and 404 answer the question; anything else, such as no answer, a 401, 403 or 5xx, is a failure.
            return result.ApiCallDetails?.HttpStatusCode switch
            {
                200 => Result.Ok(true),
                404 => Result.Ok(false),
                _ => Result.Fail<bool>(RequestFailed(ElasticSearchFailures.Describe("index exists check", result), result.ApiCallDetails?.OriginalException)),
            };
        }, cancellationToken);

    /// <summary>
    /// Creates the index with its configured mappings. <c>false</c> when it already exists, which leaves its mappings as
    /// they are; any other refusal, such as an unknown analyzer, is a failure.
    /// </summary>
    public Task<Result<bool>> CreateIndexAsync(string index, CancellationToken cancellationToken = default) =>
        clientFactory.TryWithClientAsync(index, client => CreateIndexAsync(client, index, Name(index), cancellationToken), cancellationToken);

    /// <summary>
    /// Creates <paramref name="name"/> on the server with the configured mappings of <paramref name="index"/>, and with
    /// the alias <paramref name="alias"/> when it is given.
    /// </summary>
    private async Task<Result<bool>> CreateIndexAsync(ElasticsearchClient client, string index, string name, CancellationToken cancellationToken, string? alias = null)
    {
        var request = new CreateIndexRequest(Indices.Index(name));
        if (alias is not null)
        {
            request.Aliases = new Dictionary<Name, Alias> { [alias] = new Alias() };
        }

        var properties = ElasticSearchMappings.Create(settingsManager.GetConnectionSettings(index).Mappings);
        if (properties is not null)
        {
            request.Mappings = new TypeMapping { Properties = properties };
        }

        var result = await client.Indices.CreateAsync(request, cancellationToken).ConfigureAwait(false);
        // The client reports a cancelled request as a failed response; check before logging it as an error.
        cancellationToken.ThrowIfCancellationRequested();
        if (result.IsSuccess())
        {
            return Result.Ok(true);
        }

        // An index that already exists was not created, but nothing went wrong.
        if (result.ElasticsearchServerError?.Error?.Type == "resource_already_exists_exception")
        {
            return Result.Ok(false);
        }

        logger.LogError("Creating index {Index} failed: {Error}", name, result.DebugInformation);
        return Result.Fail<bool>(RequestFailed(ElasticSearchFailures.Describe("create index", result), result.ApiCallDetails?.OriginalException));
    }

    /// <summary>The name Elasticsearch knows <paramref name="index"/> by, with the configured prefix.</summary>
    private string Name(string index) => settingsManager.GetIndexName(index);

    /// <summary>
    /// Sends the fields as a partial <c>_update</c>, which Elasticsearch merges into <c>fields</c>, replacing each
    /// field named and keeping the others; it retries on a version conflict, so two updates of different fields both
    /// apply. <c>false</c> when the document or the index is missing, which creates neither. Elasticsearch creates a
    /// missing index on an update, without the configured mappings, so the index is checked first; an index deleted
    /// between the check and the update is still created again.
    /// </summary>
    public async Task<Result<bool>> UpdateDocumentAsync(string index, string id, IDictionary<string, IList<object>> fields,
        CancellationToken cancellationToken = default)
    {
        var check = DocumentLookups.CheckUpdate(index, id, fields);
        if (check.IsFailed)
        {
            return check.ToResult<bool>();
        }

        var exists = await IndexExistsAsync(index, cancellationToken).ConfigureAwait(false);
        if (exists.IsFailed || !exists.Value)
        {
            return exists;
        }

        var doc = new Dictionary<string, object> { ["fields"] = StoredFields.WithDatesAsText(fields) };
        return await clientFactory.TryWithClientAsync(index, async client =>
        {
            if (DocumentIds.IsDotSegment(id))
            {
                return await UpdateInBulkAsync(client, index, id, doc, cancellationToken).ConfigureAwait(false);
            }

            var request = new UpdateRequest<SearchDocument, Dictionary<string, object>>(Name(index), id)
            {
                Doc = doc,
                RetryOnConflict = 3,
                Refresh = WaitFor(index),
            };
            var response = await client.UpdateAsync(request, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccess())
            {
                return Result.Ok(true);
            }

            // A missing document or index is an answer: there is nothing to update.
            return response.ApiCallDetails?.HttpStatusCode == 404
                   && response.ElasticsearchServerError?.Error?.Type is "document_missing_exception" or "index_not_found_exception"
                ? Result.Ok(false)
                : Result.Fail<bool>(RequestFailed(ElasticSearchFailures.Describe($"update of document {id}", response), response.ApiCallDetails?.OriginalException));
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The update of a <c>.</c> or <c>..</c> id, as one bulk update operation: <c>POST index/_update/..</c> would be
    /// resolved to <c>POST index/</c>, so the id goes in the body. The answers are those of the <c>_update</c>.
    /// </summary>
    private async Task<Result<bool>> UpdateInBulkAsync(ElasticsearchClient client, string index, string id,
        Dictionary<string, object> doc, CancellationToken cancellationToken)
    {
        var request = new BulkRequest(Name(index))
        {
            Operations = new BulkOperationsCollection([new BulkUpdateOperation<SearchDocument, Dictionary<string, object>>(id) { Doc = doc, RetryOnConflict = 3 }]),
            Refresh = WaitFor(index),
        };
        var response = await client.BulkAsync(request, cancellationToken).ConfigureAwait(false);
        // A request rejected as a whole, such as a 403, has no items.
        if (response.Items is not { Count: 1 })
        {
            return Result.Fail<bool>(RequestFailed(ElasticSearchFailures.Describe($"update of document {id}", response), response.ApiCallDetails?.OriginalException));
        }

        var item = response.Items.First();
        if (item.Error is null && item.Status is >= 200 and < 300)
        {
            return Result.Ok(true);
        }

        return item.Status == 404 && item.Error?.Type is "document_missing_exception" or "index_not_found_exception"
            ? Result.Ok(false)
            : Result.Fail<bool>($"Elasticsearch update of document {id} failed with HTTP {item.Status}: {item.Error?.Reason}");
    }

    private bool WaitsUntilSearchable(string index) =>
        settingsManager.GetConnectionSettings(index).WriteVisibility == WriteVisibility.WaitUntilSearchable;

    /// <summary><c>refresh=wait_for</c> when the index's writes wait until they are searchable; otherwise the engine's default.</summary>
    private Refresh? WaitFor(string index) => WaitsUntilSearchable(index) ? Refresh.WaitFor : null;

    private static string NotAcknowledged(string index) =>
        $"Adding the configured mappings to index {index} was not acknowledged in time. The mappings are not rolled back and may still apply; call EnsureIndexExistsAsync again to confirm them.";

    private static string RefreshShardsFailed(string index, long failed, long total) =>
        $"Refreshing index {index} before removing all documents failed on {failed} of {total} shards, so no documents were removed.";

    private static Error RequestFailed(string message, Exception? exception)
    {
        var error = new Error(message);
        return exception is null ? error : error.CausedBy(exception);
    }
}
