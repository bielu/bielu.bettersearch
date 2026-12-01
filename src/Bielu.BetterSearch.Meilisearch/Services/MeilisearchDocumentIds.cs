using DocumentsQuery = Meilisearch.QueryParameters.DocumentsQuery;
using MeilisearchIndex = Meilisearch.Index;

namespace Bielu.BetterSearch.Meilisearch.Services;

/// <summary>
/// Reads one document so that the caller's id can only ever address that document. The MeiliSearch client puts the
/// id unescaped into <c>indexes/{uid}/documents/{id}</c>: a <c>.</c> or <c>..</c> id is resolved away to the index or
/// the index list, and Meilisearch also resolves an escaped <c>%2E%2E</c>, so a <c>DELETE</c> of it deletes the whole
/// index. Writes therefore send ids in a request body, and a get only puts an id that Meilisearch can store, and that
/// names no sibling route, into the path.
/// </summary>
internal static class MeilisearchDocumentIds
{
    /// <summary>
    /// The routes beside <c>documents/{id}</c>. A <c>GET</c> or <c>DELETE</c> of a document stored under one of these
    /// ids answers 405 rather than reaching it (checked on Meilisearch 1.15 and 1.54), so it is read by filter instead.
    /// </summary>
    private static readonly HashSet<string> SiblingRoutes = new(StringComparer.Ordinal) { "fetch", "delete", "delete-batch", "edit" };

    /// <summary>
    /// Whether Meilisearch can store a document under <paramref name="id"/>: its document ids may only hold
    /// <c>a-z A-Z 0-9 - _</c>, so no document has any other id.
    /// </summary>
    public static bool CanBeStored(string id) =>
        id.Length > 0 && id.All(c => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '-' or '_');

    /// <summary>
    /// The document stored under <paramref name="id"/>, or <c>null</c> when no document can have that id. A missing
    /// document or index throws Meilisearch's <c>document_not_found</c> or <c>index_not_found</c> error, as
    /// <see cref="MeilisearchIndex.GetDocumentAsync{T}(string, List{string}, CancellationToken)"/> does. A returned
    /// document is accepted only when its id is the one asked for.
    /// </summary>
    public static async Task<MeilisearchDocument?> GetAsync(MeilisearchIndex index, string id, List<string>? fields,
        CancellationToken cancellationToken)
    {
        if (!CanBeStored(id))
        {
            return null;
        }

        if (SiblingRoutes.Contains(id))
        {
            // The id holds only the characters CanBeStored allows, so it needs no escaping inside the quotes. The filter
            // ignores case, so it can also match the id's other cases, each a different document: the limit takes all of
            // them (at most 2^11, for delete-batch), so the exact id is never cut off.
            var found = await index.GetDocumentsAsync<MeilisearchDocument>(
                new DocumentsQuery { Filter = $"id = \"{id}\"", Fields = fields, Limit = 1 << id.Count(char.IsAsciiLetter) },
                cancellationToken).ConfigureAwait(false);
            return found.Results.FirstOrDefault(document => document.Id == id);
        }

        var stored = await index.GetDocumentAsync<MeilisearchDocument>(id, fields, cancellationToken).ConfigureAwait(false);
        return stored.Id == id ? stored : null;
    }
}
