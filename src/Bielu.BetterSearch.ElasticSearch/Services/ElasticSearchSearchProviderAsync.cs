using Bielu.BetterSearch.Abstractions.Fields;
using Bielu.BetterSearch.Abstractions.Models;
using Bielu.BetterSearch.Abstractions.Query;
using Bielu.BetterSearch.Abstractions.Services;
using Bielu.BetterSearch.ElasticSearch.Configuration;
using Bielu.BetterSearch.Services;
using Elastic.Clients.Elasticsearch;
using Elastic.Clients.Elasticsearch.Core.Search;
using FluentResults;
using Microsoft.Extensions.Options;
using EsQuery = Elastic.Clients.Elasticsearch.QueryDsl.Query;
using Result = FluentResults.Result;

namespace Bielu.BetterSearch.ElasticSearch.Services;

internal sealed class ElasticSearchSearchProviderAsync(
    IQueryTranslateServiceAsync<EsQuery> queryTranslateServiceAsync,
    IPostFilterTranslateServiceAsync<EsQuery> postFilterTranslateService,
    IClientFactoryAsync<ElasticsearchClient> clientFactoryAsync,
    IResultMapper<SearchResponse<SearchDocument>> resultMapper,
    IOptionsMonitor<ElasticSearchOptions> optionsMonitor,
    IElasticSearchClientSettingsManager settingsManager) : ISearchProviderAsync
{
    /// <summary>Used when <c>PageSize</c> is not set, as Elasticsearch does.</summary>
    public const int DefaultPageSize = 10;

    public async Task<Result<ISearchResult>> SearchAsync(ISearchQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(query.Index))
        {
            return Result.Fail<ISearchResult>("The query needs an Index.");
        }

        var options = optionsMonitor.TryCurrentValue();
        if (options.IsFailed)
        {
            return options.ToResult<ISearchResult>();
        }

        // Checked here too for a monitor that doesn't validate, with the validator's message.
        var maxResultWindow = options.Value.MaxResultWindow;
        if (ConnectionSettingsChecks.GreaterThanZeroFailure($"{ElasticSearchOptions.ElasticSearchOptionsKey}:MaxResultWindow", maxResultWindow) is { } invalidWindow)
        {
            return Result.Fail<ISearchResult>(invalidWindow);
        }

        if (LastResultOf(query) > maxResultWindow)
        {
            return Result.Fail<ISearchResult>(
                $"Page {PageOf(query)} with PageSize {PageSizeOf(query)} reaches result {LastResultOf(query)}, past the limit of {maxResultWindow} (index.max_result_window). Narrow the query or raise MaxResultWindow with the index setting.");
        }

        var sortOrder = SortOrders.Ordered(query);
        if (sortOrder.IsFailed)
        {
            return sortOrder.ToResult<ISearchResult>();
        }

        var mainQuery = await queryTranslateServiceAsync.TranslateMainQueryAsync(query).ConfigureAwait(false);
        if (mainQuery.IsFailed)
        {
            return mainQuery.ToResult<ISearchResult>();
        }

        var postFilter = await postFilterTranslateService.TranslatePostFilterAsync(query).ConfigureAwait(false);
        if (postFilter.IsFailed)
        {
            return postFilter.ToResult<ISearchResult>();
        }

        var highlight = await TranslateHighlightAsync(query).ConfigureAwait(false);
        if (highlight.IsFailed)
        {
            return highlight.ToResult<ISearchResult>();
        }

        // The settings lookup, the client and the request all run inside TryWithClientAsync, so invalid settings
        // or a throwing client return a failed Result rather than throwing.
        return await clientFactoryAsync.TryWithClientAsync(query.Index, async client =>
        {
            var mappings = settingsManager.GetConnectionSettings(query.Index).Mappings ?? [];
            var aggregations = await ElasticSearchAggregations.TranslateAsync(query, mappings, queryTranslateServiceAsync).ConfigureAwait(false);
            if (aggregations.IsFailed)
            {
                return aggregations.ToResult<ISearchResult>();
            }

            var request = CreateRequest(query, settingsManager.GetIndexName(query.Index), mainQuery.Value, postFilter.Value, maxResultWindow, sortOrder.Value, mappings);
            request.Highlight = highlight.Value;
            request.Aggregations = aggregations.Value;
            var response = await client.SearchAsync<SearchDocument>(request, cancellationToken).ConfigureAwait(false);
            // The client reports a cancelled request as an invalid response; the caller cancelled, so say that instead.
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsValidResponse)
            {
                var failure = ElasticSearchFailures.Describe("search", response);
                return Result.Fail<ISearchResult>(aggregations.Value != null ? ElasticSearchAggregations.TextFieldFailure(failure) ?? failure : failure);
            }

            // Partial results are disallowed in the request; this guards against a cluster that returns them anyway.
            if (response.TimedOut || response.Shards.Failed > 0)
            {
                return Result.Fail<ISearchResult>(
                    $"Elasticsearch returned incomplete results: timed out {response.TimedOut}, {response.Shards.Failed} of {response.Shards.Total} shards failed.");
            }

            var result = resultMapper.MapResult(response, query);
            if (aggregations.Value != null)
            {
                var facets = ElasticSearchAggregations.Map(query.FacetQueries, response.Aggregations);
                if (facets.IsFailed)
                {
                    return facets.ToResult<ISearchResult>();
                }

                result = new BaseSearchResults { Items = result.Items, Pagination = result.Pagination, Aggregations = facets.Value };
            }
            return Result.Ok(result);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Gets the document with <c>GET index/_doc/id</c>. <c>null</c> when Elasticsearch answers that the document or
    /// the index is missing. A 404 without that answer is a failure.
    /// </summary>
    public async Task<Result<SearchDocument?>> GetDocumentAsync(string index, string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var check = DocumentLookups.CheckGet(index, id);
        if (check.IsFailed)
        {
            return check.ToResult<SearchDocument?>();
        }

        return await clientFactoryAsync.TryWithClientAsync<SearchDocument?>(index, async client =>
        {
            if (DocumentIds.IsDotSegment(id))
            {
                return await MultiGetAsync(client, index, id, cancellationToken).ConfigureAwait(false);
            }

            var response = await client.GetAsync<SearchDocument>(new GetRequest(settingsManager.GetIndexName(index), id), cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            // A 404 is an answer only when Elasticsearch gave it: index_not_found_exception, or a get response that
            // names the index and says found false. Any other 404, such as one from a proxy, is a failure.
            var notFound = response.ApiCallDetails?.HttpStatusCode == 404;
            if (notFound
                && (response.ElasticsearchServerError?.Error?.Type == "index_not_found_exception"
                    || (response.ElasticsearchServerError is null && !response.Found && !string.IsNullOrEmpty(response.Index))))
            {
                return Result.Ok<SearchDocument?>(null);
            }

            if (notFound || !response.IsValidResponse)
            {
                return Result.Fail<SearchDocument?>(ElasticSearchFailures.Describe($"get of document {id}", response));
            }

            return Result.Ok<SearchDocument?>(response.Found
                ? StoredFields.ToDocument(response.Id, response.Source?.Type, index, response.Source?.Fields)
                : null);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The get of a <c>.</c> or <c>..</c> id, with <c>_mget</c>: <c>GET index/_doc/..</c> would be resolved to
    /// <c>GET index/</c>, so the id goes in the body. A document is returned only when its id is the one asked for.
    /// </summary>
    private async Task<Result<SearchDocument?>> MultiGetAsync(ElasticsearchClient client, string index, string id,
        CancellationToken cancellationToken)
    {
        var response = await client.MultiGetAsync<SearchDocument>(new MultiGetRequest(settingsManager.GetIndexName(index)) { Ids = new Ids([id]) }, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (!response.IsValidResponse || response.Docs is not { Count: 1 })
        {
            return Result.Fail<SearchDocument?>(ElasticSearchFailures.Describe($"get of document {id}", response));
        }

        return response.Docs.First().Match(
            found => Result.Ok<SearchDocument?>(found.Found && found.Id == id
                ? StoredFields.ToDocument(found.Id, found.Source?.Type, index, found.Source?.Fields)
                : null),
            failed => failed.Error.Type == "index_not_found_exception"
                ? Result.Ok<SearchDocument?>(null)
                : Result.Fail<SearchDocument?>($"Elasticsearch get of document {id} failed: {failed.Error.Reason}"));
    }

    /// <summary>
    /// Counts with <c>_count</c>, which is exact, on the main query and the post filter together, as a search
    /// returns the hits that match both.
    /// </summary>
    public async Task<Result<long>> CountAsync(ISearchQuery query, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var check = DocumentLookups.CheckCount(query.Index);
        if (check.IsFailed)
        {
            return check.ToResult<long>();
        }

        var mainQuery = await queryTranslateServiceAsync.TranslateMainQueryAsync(query).ConfigureAwait(false);
        if (mainQuery.IsFailed)
        {
            return mainQuery.ToResult<long>();
        }

        var postFilter = await postFilterTranslateService.TranslatePostFilterAsync(query).ConfigureAwait(false);
        if (postFilter.IsFailed)
        {
            return postFilter.ToResult<long>();
        }

        var countQuery = postFilter.Value is null
            ? mainQuery.Value
            : new Elastic.Clients.Elasticsearch.QueryDsl.BoolQuery { Must = [mainQuery.Value], Filter = [postFilter.Value] };
        return await clientFactoryAsync.TryWithClientAsync(query.Index, async client =>
        {
            var response = await client.CountAsync(new CountRequest(Indices.Index(settingsManager.GetIndexName(query.Index))) { Query = countQuery }, cancellationToken).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (!response.IsValidResponse)
            {
                return Result.Fail<long>(ElasticSearchFailures.Describe("count", response));
            }

            return response.Shards.Failed > 0
                ? Result.Fail<long>($"Elasticsearch returned an incomplete count: {response.Shards.Failed} of {response.Shards.Total} shards failed.")
                : Result.Ok(response.Count);
        }, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The <c>highlight</c> section for the query's <c>HighlightQueries</c>, or <c>null</c> when it has none. Each
    /// field is highlighted where the main query matched it, or where its own highlight query does when it has one;
    /// all fields is <c>fields.*</c>. Fragments use Elasticsearch's default size and count.
    /// </summary>
    /// <summary>Sends <c>HEAD /</c> with the client of <paramref name="index"/>, or of the shared settings when it is <c>null</c>.</summary>
    public Task<Result> PingAsync(string? index = null, CancellationToken cancellationToken = default) =>
        clientFactoryAsync.TryWithClientAsync(index ?? string.Empty, async client =>
        {
            var response = await client.PingAsync(cancellationToken).ConfigureAwait(false);
            return response.IsValidResponse ? Result.Ok() : Result.Fail(ElasticSearchFailures.Describe("ping", response));
        }, cancellationToken);

    private async Task<Result<Highlight?>> TranslateHighlightAsync(ISearchQuery query)
    {
        var requested = Highlights.Requested(query, ElasticSearchFieldNames.Resolve);
        if (requested.IsFailed || requested.Value.Count == 0)
        {
            return requested.IsFailed ? requested.ToResult<Highlight?>() : Result.Ok<Highlight?>(null);
        }

        var fields = new Dictionary<Field, HighlightField>();
        foreach (var (field, request) in requested.Value)
        {
            var ownQuery = Highlights.OwnQuery(request);
            if (ownQuery.IsFailed)
            {
                return ownQuery.ToResult<Highlight?>();
            }

            var highlightField = new HighlightField();
            if (ownQuery.Value != null)
            {
                var translated = await queryTranslateServiceAsync.TranslateMainQueryAsync(new SearchQuery { Index = query.Index, Query = ownQuery.Value }).ConfigureAwait(false);
                if (translated.IsFailed)
                {
                    return translated.ToResult<Highlight?>();
                }

                highlightField.HighlightQuery = translated.Value;
            }

            fields[field] = highlightField;
        }

        return Result.Ok<Highlight?>(new Highlight
        {
            Fields = fields,
            // Escapes the document text, so only the tags are markup.
            Encoder = HighlighterEncoder.Html,
            PreTags = [SearchHit.HighlightPreTag],
            PostTags = [SearchHit.HighlightPostTag]
        });
    }

    private static int PageOf(ISearchQuery query) => Paging.PageOf(query);

    private static int PageSizeOf(ISearchQuery query) => Paging.PageSizeOf(query, DefaultPageSize);

    /// <summary>The position of the page's last result, in <c>long</c> so a large page can't overflow.</summary>
    private static long LastResultOf(ISearchQuery query) => (long)PageOf(query) * PageSizeOf(query);

    private static SearchRequest CreateRequest(ISearchQuery query, string indexName, EsQuery mainQuery, EsQuery? postFilter, int maxResultWindow,
        IReadOnlyList<ISortOrderField> sortOrder, IReadOnlyList<ElasticSearchFieldMapping> mappings)
    {
        var pageSize = PageSizeOf(query);
        var request = new SearchRequest(indexName)
        {
            Query = mainQuery,
            PostFilter = postFilter,
            From = (PageOf(query) - 1) * pageSize,
            Size = pageSize,
            AllowPartialSearchResults = false,
            // Counts exactly as far as a page can reach, so every page TotalPages names can be fetched.
            TrackTotalHits = new TrackHits(maxResultWindow)
        };

        if (sortOrder.Count > 0)
        {
            request.Sort = sortOrder
                .Select(sort => new SortOptions
                {
                    Field = new FieldSort
                    {
                        // A field mapped as text sorts on its keyword sub-field.
                        Field = FieldMappings.SortField(ElasticSearchFieldNames.Resolve(sort.FieldName), mappings),
                        Order = sort.Desc ? SortOrder.Desc : SortOrder.Asc
                    }
                })
                .ToList();
        }

        var properties = query.Properties?.Where(property => !string.IsNullOrWhiteSpace(property)).ToList();
        if (properties is { Count: > 0 })
        {
            string[] metadata = [nameof(SearchDocument.Id), nameof(SearchDocument.Type), nameof(SearchDocument.Index)];
            request.Source = new SourceConfig(new SourceFilter
            {
                Includes = Fields.FromStrings(metadata
                    .Select(name => name.ToLowerInvariant())
                    .Concat(properties.Select(ElasticSearchFieldNames.Resolve))
                    .ToArray())
            });
        }

        return request;
    }
}
