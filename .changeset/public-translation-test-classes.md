---
"bielu-bettersearch": patch
---

Run the shared `SubQueryTranslationTestBase` tests on Meilisearch and Typesense, whose test classes were `internal` and so never ran under xUnit. The Typesense provider now fails a `StringRangeSubQuery` with neither `MinValue` nor `MaxValue` with the message every other provider gives (`StringRangeSubQuery has neither MinValue nor MaxValue; set at least one bound.`), instead of its "not supported" message. AGENTS.md now says a test class must be `public`.
