using Bielu.BetterSearch.Abstractions.Models;
using Bielu.BetterSearch.Abstractions.Query;
using Bielu.BetterSearch.Abstractions.Query.SubQueries;
using Bielu.BetterSearch.Abstractions.Services;
using Shouldly;

namespace Bielu.BetterSearch.Tests;

/// <summary>
/// <c>GetDocumentAsync</c>, <c>CountAsync</c> and <c>UpdateDocumentAsync</c> through the services, inherited by every
/// provider's tests. A provider that keeps no stored fields fails a get and an update with its own message.
/// </summary>
public abstract class DocumentOperationsTestBase(
    ISearchServiceAsync searchService,
    IIndexingServiceAsync indexingService,
    IIndexingProviderAsync indexingProvider)
{
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    private static readonly DateTime Published = new(2024, 3, 15, 10, 30, 0, DateTimeKind.Utc);

    /// <summary>Whether the provider stores fields, so it can return a document and merge an update into it.</summary>
    protected abstract bool StoresFields { get; }

    /// <summary>The message a provider that does not store fields fails a get with.</summary>
    protected virtual string UnsupportedGetMessage => string.Empty;

    /// <summary>The message a provider that does not store fields fails an update with.</summary>
    protected virtual string UnsupportedUpdateMessage => string.Empty;

    /// <summary>Whether counting on a missing index fails, as a search there does; Lifti creates the index instead.</summary>
    protected virtual bool CountOnMissingIndexFails => true;

    /// <summary>Makes the documents indexed so far searchable; nothing to do where indexing already is.</summary>
    protected virtual Task RefreshAsync(string index) => Task.CompletedTask;

    private static SearchDocument Item(string index, string id, string category, long rank) => new()
    {
        Id = id,
        Type = "Item",
        Index = index,
        Fields = new Dictionary<string, IList<object>>
        {
            { "Category", [category] },
            { "Rank", [rank] },
            { "Published", [Published] }
        }
    };

    private static SearchQuery CategoryQuery(string index, string category) =>
        SearchTestHelpers.Query(index, Occurrence.Must, new TermSubQuery { Field = "Category", Value = category });

    private async Task IndexAsync(string index, params SearchDocument[] documents)
    {
        var indexed = await indexingService.IndexMultipleDocumentsAsync(documents, Token);
        indexed.IsSuccess.ShouldBeTrue(string.Join("; ", indexed.Errors.Select(error => error.Message)));
        await RefreshAsync(index);
    }

    private async Task DeleteIndexAsync(string index)
    {
        try
        {
            await indexingProvider.DeleteIndexAsync(index, CancellationToken.None);
        }
        catch
        {
            // Cleanup must not hide the test's own failure.
        }
    }

    [Fact]
    public async Task GetDocumentAsync_IndexedDocument_ReturnsItsFields()
    {
        var index = $"get-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index, Item(index, "a", "news", 3), Item(index, "b", "blog", 7));

            var result = await searchService.GetDocumentAsync(index, "b", Token);

            if (!StoresFields)
            {
                result.IsFailed.ShouldBeTrue();
                result.Errors.Single().Message.ShouldBe(UnsupportedGetMessage);
                return;
            }

            result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
            var document = result.Value.ShouldNotBeNull();
            document.Id.ShouldBe("b");
            document.Type.ShouldBe("Item");
            document.Index.ShouldBe(index);
            document.Fields["Category"].ShouldBe(["blog"]);
            document.Fields["Rank"].ShouldBe([7L]);
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Fact]
    public async Task SearchAsync_Hit_HoldsTheDocumentGetDocumentAsyncReturnsAndCanBeWrittenBack()
    {
        var index = $"get-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index, Item(index, "a", "news", 3), Item(index, "b", "blog", 7));

            var search = await searchService.SearchAsync(CategoryQuery(index, "blog"), Token);

            search.IsSuccess.ShouldBeTrue(string.Join("; ", search.Errors.Select(error => error.Message)));
            var hit = search.Value.Items.ShouldHaveSingleItem().Document;
            hit.Id.ShouldBe("b");
            hit.Index.ShouldBe(index);
            if (!StoresFields)
            {
                return;
            }

            var get = await searchService.GetDocumentAsync(index, "b", Token);
            get.IsSuccess.ShouldBeTrue(string.Join("; ", get.Errors.Select(error => error.Message)));
            var stored = get.Value.ShouldNotBeNull();
            hit.Type.ShouldBe(stored.Type);
            hit.Type.ShouldBe("Item");
            hit.Index.ShouldBe(stored.Index);
            hit.Fields.Keys.ShouldBe(stored.Fields.Keys, ignoreOrder: true);
            foreach (var (name, values) in stored.Fields)
            {
                hit.Fields[name].ShouldBe(values, $"field {name}");
            }

            // The hit's document goes back to IndexDocumentAsync as it is, with no copy.
            hit.Fields["Category"] = ["news"];
            var written = await indexingService.IndexDocumentAsync(hit, Token);
            written.IsSuccess.ShouldBeTrue(string.Join("; ", written.Errors.Select(error => error.Message)));
            await RefreshAsync(index);
            var count = await searchService.CountAsync(CategoryQuery(index, "news"), Token);
            count.IsSuccess.ShouldBeTrue(string.Join("; ", count.Errors.Select(error => error.Message)));
            count.Value.ShouldBe(2);
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Fact]
    public async Task GetDocumentAsync_MissingDocument_ReturnsNull()
    {
        var index = $"get-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index, Item(index, "a", "news", 3));

            var result = await searchService.GetDocumentAsync(index, "missing", Token);

            if (!StoresFields)
            {
                result.Errors.Single().Message.ShouldBe(UnsupportedGetMessage);
                return;
            }

            result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
            result.Value.ShouldBeNull();
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Fact]
    public async Task GetDocumentAsync_MissingIndex_ReturnsNull()
    {
        var result = await searchService.GetDocumentAsync($"get-missing-{Guid.NewGuid():N}", "a", Token);

        if (!StoresFields)
        {
            result.Errors.Single().Message.ShouldBe(UnsupportedGetMessage);
            return;
        }

        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
        result.Value.ShouldBeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task GetDocumentAsync_NoId_ReturnsFailedResult(string? id)
    {
        var result = await searchService.GetDocumentAsync($"get-{Guid.NewGuid():N}", id!, Token);

        result.IsFailed.ShouldBeTrue();
        result.Errors.Single().Message.ShouldBe("GetDocumentAsync needs a document id.");
    }

    /// <summary>The page asked for holds one hit, so a count read from it, or capped at the page, would be 1.</summary>
    [Fact]
    public async Task CountAsync_Query_ReturnsEveryMatchIgnoringThePage()
    {
        var index = $"count-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index,
                Item(index, "a", "news", 1),
                Item(index, "b", "blog", 2),
                Item(index, "c", "news", 3),
                Item(index, "d", "news", 4));
            var query = CategoryQuery(index, "news");
            query.PageSize = 1;
            query.Page = 2;

            var news = await searchService.CountAsync(query, Token);
            var none = await searchService.CountAsync(CategoryQuery(index, "sport"), Token);

            news.IsSuccess.ShouldBeTrue(string.Join("; ", news.Errors.Select(error => error.Message)));
            news.Value.ShouldBe(3);
            none.IsSuccess.ShouldBeTrue(string.Join("; ", none.Errors.Select(error => error.Message)));
            none.Value.ShouldBe(0);
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Fact]
    public async Task CountAsync_MissingIndex_FailsAsSearchDoes()
    {
        var index = $"count-missing-{Guid.NewGuid():N}";
        try
        {
            var result = await searchService.CountAsync(CategoryQuery(index, "news"), Token);

            if (CountOnMissingIndexFails)
            {
                result.IsFailed.ShouldBeTrue();
                result.Errors.Single().Message.ShouldContain("index");
            }
            else
            {
                result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
                result.Value.ShouldBe(0);
            }
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Fact]
    public async Task CountAsync_NoIndex_ReturnsFailedResult()
    {
        var result = await searchService.CountAsync(new SearchQuery { Index = " " }, Token);

        result.IsFailed.ShouldBeTrue();
        result.Errors.Single().Message.ShouldBe("The query needs an Index.");
    }

    /// <summary>
    /// Changes <c>Category</c> only. The new value is stored and searchable, the old one no longer matches, and the
    /// fields left out, <c>Rank</c> and the date <c>Published</c>, keep their values and stay searchable.
    /// </summary>
    [Fact]
    public async Task UpdateDocumentAsync_ExistingDocument_ReplacesNamedFieldsAndKeepsOthers()
    {
        var index = $"update-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index, Item(index, "a", "news", 3), Item(index, "b", "news", 7));

            var result = await indexingService.UpdateDocumentAsync(index, "b",
                new Dictionary<string, IList<object>> { { "Category", ["blog"] } }, Token);

            if (!StoresFields)
            {
                result.IsFailed.ShouldBeTrue();
                result.Errors.Single().Message.ShouldBe(UnsupportedUpdateMessage);
                return;
            }

            result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
            result.Value.ShouldBeTrue();
            await RefreshAsync(index);

            var document = (await searchService.GetDocumentAsync(index, "b", Token)).Value.ShouldNotBeNull();
            document.Fields["Category"].ShouldBe(["blog"]);
            document.Fields["Rank"].ShouldBe([7L]);
            (await searchService.SearchIdsAsync(CategoryQuery(index, "blog"), Token)).ShouldBe(["b"]);
            (await searchService.SearchIdsAsync(CategoryQuery(index, "news"), Token)).ShouldBe(["a"]);
            var published = SearchTestHelpers.Query(index, Occurrence.Must,
                new DateRangeSubQuery { Field = "Published", MinValue = Published.AddDays(-1), MaxValue = Published.AddDays(1) });
            (await searchService.SearchIdsAsync(published, Token)).ShouldBe(["a", "b"]);
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Fact]
    public async Task UpdateDocumentAsync_MissingDocument_ReturnsFalseAndCreatesNothing()
    {
        var index = $"update-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index, Item(index, "a", "news", 3));

            var result = await indexingService.UpdateDocumentAsync(index, "missing",
                new Dictionary<string, IList<object>> { { "Category", ["blog"] } }, Token);

            if (!StoresFields)
            {
                result.Errors.Single().Message.ShouldBe(UnsupportedUpdateMessage);
                return;
            }

            result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
            result.Value.ShouldBeFalse();
            await RefreshAsync(index);
            (await searchService.GetDocumentAsync(index, "missing", Token)).Value.ShouldBeNull();
            (await searchService.CountAsync(new SearchQuery { Index = index }, Token)).Value.ShouldBe(1);
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Fact]
    public async Task UpdateDocumentAsync_MissingIndex_ReturnsFalseAndCreatesNoIndex()
    {
        var index = $"update-missing-{Guid.NewGuid():N}";
        try
        {
            var result = await indexingService.UpdateDocumentAsync(index, "a",
                new Dictionary<string, IList<object>> { { "Category", ["blog"] } }, Token);

            if (!StoresFields)
            {
                result.Errors.Single().Message.ShouldBe(UnsupportedUpdateMessage);
                return;
            }

            result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
            result.Value.ShouldBeFalse();
            var exists = await indexingProvider.IndexExistsAsync(index, Token);
            exists.IsSuccess.ShouldBeTrue(string.Join("; ", exists.Errors.Select(error => error.Message)));
            exists.Value.ShouldBeFalse();
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Fact]
    public async Task UpdateDocumentAsync_NullValue_ReturnsFailedResult()
    {
        var result = await indexingService.UpdateDocumentAsync($"update-{Guid.NewGuid():N}", "a",
            new Dictionary<string, IList<object>> { { "Category", ["blog", null!] } }, Token);

        result.IsFailed.ShouldBeTrue();
        result.Errors.Single().Message.ShouldBe("The update of document a has null values in fields (Category); leave them out of the list.");
    }

    [Fact]
    public async Task UpdateDocumentAsync_NoFields_ReturnsFailedResult()
    {
        var result = await indexingService.UpdateDocumentAsync($"update-{Guid.NewGuid():N}", "a",
            new Dictionary<string, IList<object>>(), Token);

        result.IsFailed.ShouldBeTrue();
        result.Errors.Single().Message.ShouldBe("The update of document a has no fields; pass at least one field to change.");
    }

    /// <summary>
    /// Fails unless <paramref name="index"/> still exists and holds <paramref name="news"/> documents in the news
    /// category and <paramref name="blog"/> in the blog one, so a write that reached the index or another document shows.
    /// </summary>
    private async Task ShouldBeUnchangedAsync(string index, long news, long blog)
    {
        await RefreshAsync(index);
        var exists = await indexingProvider.IndexExistsAsync(index, Token);
        exists.IsSuccess.ShouldBeTrue(string.Join("; ", exists.Errors.Select(error => error.Message)));
        exists.Value.ShouldBeTrue();
        foreach (var (category, expected) in new[] { ("news", news), ("blog", blog) })
        {
            var count = await searchService.CountAsync(CategoryQuery(index, category), Token);
            count.IsSuccess.ShouldBeTrue(string.Join("; ", count.Errors.Select(error => error.Message)));
            count.Value.ShouldBe(expected, $"documents in {category}");
        }
    }

    /// <summary>
    /// A <c>.</c> or <c>..</c> id put in a request path is resolved away, so the request would address the index or
    /// the index list instead of one document. Removing it must remove nothing, as removing a missing document does.
    /// </summary>
    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task RemoveDocumentAsync_DotSegmentId_LeavesTheIndexAndItsDocuments(string id)
    {
        var index = $"remove-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index, Item(index, "a", "news", 3), Item(index, "b", "blog", 7));

            var result = await indexingService.RemoveDocumentAsync(new DeleteDocumentRequest { Id = id, Index = index }, Token);

            result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
            await ShouldBeUnchangedAsync(index, 1, 1);
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task GetDocumentAsync_DotSegmentId_ReturnsNull(string id)
    {
        var index = $"get-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index, Item(index, "a", "news", 3), Item(index, "b", "blog", 7));

            var result = await searchService.GetDocumentAsync(index, id, Token);

            if (!StoresFields)
            {
                result.Errors.Single().Message.ShouldBe(UnsupportedGetMessage);
                return;
            }

            result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
            result.Value.ShouldBeNull();
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    public async Task UpdateDocumentAsync_DotSegmentId_ReturnsFalseAndChangesNothing(string id)
    {
        var index = $"update-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index, Item(index, "a", "news", 3), Item(index, "b", "blog", 7));

            var result = await indexingService.UpdateDocumentAsync(index, id,
                new Dictionary<string, IList<object>> { { "Category", ["blog"] } }, Token);

            if (!StoresFields)
            {
                result.Errors.Single().Message.ShouldBe(UnsupportedUpdateMessage);
                return;
            }

            result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
            result.Value.ShouldBeFalse();
            await ShouldBeUnchangedAsync(index, 1, 1);
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    /// <summary>
    /// Whether the engine can store a document under <paramref name="id"/>. Meilisearch allows only
    /// <c>a-z A-Z 0-9 - _</c> in an id, so it rejects <c>.</c> and <c>..</c>.
    /// </summary>
    protected virtual bool StoresId(string id) => true;

    /// <summary>
    /// Ids a client puts in a request path that would address something else: <c>.</c> and <c>..</c>, which are
    /// resolved away, and ids naming an endpoint beside a document's, such as Meilisearch's <c>documents/fetch</c> and
    /// <c>documents/delete-batch</c>, Typesense's <c>documents/export</c> and <c>documents/search</c>, and
    /// Elasticsearch's <c>_search</c> and <c>_update</c>. Indexing one document, then getting, updating and removing it,
    /// must reach that document and nothing else.
    /// </summary>
    [Theory]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("fetch")]
    [InlineData("delete")]
    [InlineData("delete-batch")]
    [InlineData("edit")]
    [InlineData("export")]
    [InlineData("search")]
    [InlineData("_search")]
    [InlineData("_update")]
    [InlineData("_source")]
    public async Task DocumentOperations_IdInRequestPath_AddressOnlyThatDocument(string id)
    {
        var index = $"path-{Guid.NewGuid():N}";
        try
        {
            await IndexAsync(index, Item(index, "a", "news", 3));

            var indexed = await indexingService.IndexDocumentAsync(Item(index, id, "news", 7), Token);

            if (!StoresId(id))
            {
                indexed.IsFailed.ShouldBeTrue();
                await ShouldBeUnchangedAsync(index, 1, 0);
                return;
            }

            indexed.IsSuccess.ShouldBeTrue(string.Join("; ", indexed.Errors.Select(error => error.Message)));
            await ShouldHoldAsync(index, ["a", id], []);
            await UpdateAndRemoveOnlyAsync(index, id, ["a"]);
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }

    /// <summary>
    /// Fails unless <paramref name="index"/> still exists and the news and blog categories hold exactly the documents
    /// <paramref name="news"/> and <paramref name="blog"/>, so a write that reached another document shows by its id.
    /// </summary>
    private async Task ShouldHoldAsync(string index, string[] news, string[] blog)
    {
        await ShouldBeUnchangedAsync(index, news.Length, blog.Length);
        (await searchService.SearchIdsAsync(CategoryQuery(index, "news"), Token)).ShouldBe(news, ignoreOrder: true);
        (await searchService.SearchIdsAsync(CategoryQuery(index, "blog"), Token)).ShouldBe(blog, ignoreOrder: true);
    }

    /// <summary>
    /// Gets <paramref name="id"/>, indexed in news with rank 7, moves it to blog and removes it, checking after each
    /// step that it reached that document and that <paramref name="others"/>, all in news, stayed where they were.
    /// </summary>
    private async Task UpdateAndRemoveOnlyAsync(string index, string id, string[] others)
    {
        if (StoresFields)
        {
            var get = await searchService.GetDocumentAsync(index, id, Token);
            get.IsSuccess.ShouldBeTrue(string.Join("; ", get.Errors.Select(error => error.Message)));
            var document = get.Value.ShouldNotBeNull();
            document.Id.ShouldBe(id);
            document.Fields["Rank"].ShouldBe([7L]);

            var update = await indexingService.UpdateDocumentAsync(index, id,
                new Dictionary<string, IList<object>> { { "Category", ["blog"] } }, Token);
            update.IsSuccess.ShouldBeTrue(string.Join("; ", update.Errors.Select(error => error.Message)));
            update.Value.ShouldBeTrue();
            await ShouldHoldAsync(index, others, [id]);
        }

        var remove = await indexingService.RemoveDocumentAsync(new DeleteDocumentRequest { Id = id, Index = index }, Token);

        remove.IsSuccess.ShouldBeTrue(string.Join("; ", remove.Errors.Select(error => error.Message)));
        await ShouldHoldAsync(index, others, []);
    }

    /// <summary>
    /// Ids that differ only in case are different documents. Meilisearch filters ignore case, so a lookup by filter
    /// must not stop at a document stored under another case of the same id.
    /// </summary>
    [Theory]
    [InlineData("fetch")]
    [InlineData("delete-batch")]
    [InlineData("item")]
    public async Task DocumentOperations_IdsDifferingOnlyInCase_AddressOnlyTheExactId(string id)
    {
        var index = $"case-{Guid.NewGuid():N}";
        string[] others = [id.ToUpperInvariant(), char.ToUpperInvariant(id[0]) + id[1..]];
        try
        {
            await IndexAsync(index, Item(index, others[0], "news", 3), Item(index, others[1], "news", 5));
            await IndexAsync(index, Item(index, id, "news", 7));
            await ShouldHoldAsync(index, [.. others, id], []);

            await UpdateAndRemoveOnlyAsync(index, id, others);
        }
        finally
        {
            await DeleteIndexAsync(index);
        }
    }
}
