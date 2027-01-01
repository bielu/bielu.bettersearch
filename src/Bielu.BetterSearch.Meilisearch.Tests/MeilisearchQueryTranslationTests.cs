using Bielu.BetterSearch.Abstractions.Query;
using Bielu.BetterSearch.Abstractions.Query.SubQueries;
using Bielu.BetterSearch.Abstractions.Services;
using Bielu.BetterSearch.Meilisearch.Services;
using Bielu.BetterSearch.Tests;
using FluentResults;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Bielu.BetterSearch.Meilisearch.Tests;

/// <summary>
/// The shared translation tests. xUnit runs public classes only, and <see cref="MeilisearchFilter"/> is internal, so
/// the class runs them over <see cref="object"/>, with each registered translator behind an adapter.
/// </summary>
public sealed class MeilisearchQueryTranslationTests(IServiceProvider services)
    : SubQueryTranslationTestBase<object>(Adapt(services))
{
    private static List<ISubQueryTranslator<object>> Adapt(IServiceProvider services)
    {
        var translators = services.GetRequiredService<IEnumerable<ISubQueryTranslator<MeilisearchFilter>>>().ToList();
        return translators.Select(translator => (ISubQueryTranslator<object>)new ObjectTranslator(translator, translators)).ToList();
    }

    private static readonly DateTimeOffset OffsetDate = new(2026, 11, 8, 1, 0, 0, 120, TimeSpan.FromHours(1));

    protected override string Render(object translated) => ((MeilisearchFilter)translated).Expression;

    // Meilisearch prefix filters only take string values, so a number fails instead of being formatted.
    public override async Task PrefixSubQuery_CommaDecimalCulture_SendsInvariantValue()
        => await SubQueryTranslationShouldFailAsync(new PrefixSubQuery { Field = "Name", Value = 3.5 });

    public override async Task PrefixPhraseSubQuery_CommaDecimalCulture_SendsInvariantValue()
        => await SubQueryTranslationShouldFailAsync(new PrefixPhraseSubQuery { Field = "Name", Value = 3.5 });

    public override async Task PrefixSubQuery_DateValue_SendsIsoDateInUtc()
        => await SubQueryTranslationShouldFailAsync(new PrefixSubQuery { Field = "Born", Value = Date });

    public override async Task PrefixPhraseSubQuery_DateValue_SendsIsoDateInUtc()
        => await SubQueryTranslationShouldFailAsync(new PrefixPhraseSubQuery { Field = "Born", Value = Date });

    // Dates are filtered on the copy stored as Unix milliseconds, so the filter carries the instant as a number.
    public override async Task TermSubQuery_DateValue_SendsIsoDateInUtc()
        => await ShouldRenderAsync(new TermSubQuery { Field = "Born", Value = OffsetDate }, $"dates.Born = {OffsetDate.ToUnixTimeMilliseconds()}");

    public override async Task TermsSubQuery_DateValue_SendsIsoDateInUtc()
        => await ShouldRenderAsync(new TermsSubQuery { Field = "Born", Value = [OffsetDate] }, $"dates.Born = {OffsetDate.ToUnixTimeMilliseconds()}");

    // Meilisearch rejects every FuzzySubQuery, whatever its value; see FuzzyQueryShouldBeTranslatable.
    public override async Task FuzzyQuery_CommaDecimalCulture_SendsInvariantValue()
        => await SubQueryTranslationShouldFailAsync(new FuzzySubQuery { Field = "Name", Value = 3.5 });

    public override async Task FuzzyQuery_DateValue_ReturnsFailedResult()
        => await SubQueryTranslationShouldFailAsync(new FuzzySubQuery { Field = "Born", Value = Date });

    public override async Task FuzzyQuery_DateTimeOffsetValue_ReturnsFailedResult()
        => await SubQueryTranslationShouldFailAsync(new FuzzySubQuery { Field = "Born", Value = new DateTimeOffset(Date) });

    public override async Task FuzzyQuery_BooleanValue_ReturnsFailedResult()
        => await SubQueryTranslationShouldFailAsync(new FuzzySubQuery { Field = "Born", Value = true });

    public override async Task FuzzyQueryShouldBeTranslatable()
        => await SubQueryTranslationShouldFailAsync(new FuzzySubQuery { Field = "Name", Value = "jnae" });

    private async Task ShouldRenderAsync(ISearchSubQuery subQuery, string expected)
    {
        var result = await TranslateAsync(subQuery);
        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
        Render(result.Value).ShouldBe(expected);
    }

    /// <summary>A translator as an <see cref="ISubQueryTranslator{T}"/> of <see cref="object"/>, translating nested queries with every translator.</summary>
    private sealed class ObjectTranslator(ISubQueryTranslator<MeilisearchFilter> translator, IReadOnlyList<ISubQueryTranslator<MeilisearchFilter>> all)
        : ISubQueryTranslator<object>
    {
        public bool CanTranslate(ISearchSubQuery query) => translator.CanTranslate(query);

        public async Task<Result<object>> TranslateAsync(ISearchSubQuery query, IEnumerable<ISubQueryTranslator<object>> subQueryTranslators)
        {
            var result = await translator.TranslateAsync(query, all);
            return result.IsFailed ? result.ToResult<object>() : Result.Ok<object>(result.Value).WithSuccesses(result.Successes);
        }
    }
}
