---
"bielu-bettersearch": patch
---

A document id can no longer address anything but that one document on Meilisearch, Elasticsearch and OpenSearch.

Meilisearch: the MeiliSearch client put the id unescaped into `indexes/{uid}/documents/{id}`, so `RemoveDocumentAsync("..", index)` deleted the whole index and returned `Ok`, a get of `.` or `..` returned a document built from another resource (the document list or the index), and a document stored under `fetch`, `delete`, `delete-batch` or `edit` could not be read, updated or removed (Meilisearch answers 405). `RemoveDocumentAsync` now sends the id in the body of a batch deletion. `GetDocumentAsync` and `UpdateDocumentAsync` return `null` and `false` for an id with a character Meilisearch does not allow in a document id (anything but `a-z A-Z 0-9 - _`), as for a missing document, read the four ids that name sibling routes through a filtered document fetch, and accept a returned document only when its id is the one asked for.

Elasticsearch and OpenSearch: their clients put the id into the request path, where `.` and `..` were resolved away, so `RemoveDocumentAsync("..", index)` deleted the whole index, and a get, an update or a single-document index of `.` or `..` reached the index, or a route beside the document, instead of the document. For those two ids the providers now send the id in a request body: a bulk index, a bulk delete, `_mget` and a bulk update, with the same answers as the usual request.

The shared `DocumentOperationsTestBase` now checks `.`, `..` and ids naming sibling endpoints on every provider, and `DocumentIds.IsDotSegment` is the one rule for dot ids, Typesense's included. AGENTS.md has a new review rule, "Ids and names in request paths".
