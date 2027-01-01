using Bielu.BetterSearch.Abstractions.Query;
using Bielu.BetterSearch.Abstractions.Query.SubQueries;
using Bielu.BetterSearch.Abstractions.Services;
using Bielu.BetterSearch.Tests;
using Bielu.BetterSearch.Typesense.Services;
using FluentResults;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Bielu.BetterSearch.Typesense.Tests;

/// <summary>
/// The shared translation tests. xUnit runs public classes only, and <see cref="TypesenseFilter"/> is internal, so
/// the class runs them over <see cref="object"/>, with each registered translator behind an adapter. The filter's own
/// tests are in TypesenseFilterTranslationTests.
/// </summary>
public sealed class TypesenseQueryTranslationTests(IServiceProvider services)
    : SubQueryTranslationTestBase<object>(Adapt(services))
{
    private static readonly DateTimeOffset OffsetDate = new(2026, 11, 8, 1, 0, 0, 120, TimeSpan.FromHours(1));

    private static List<ISubQueryTranslator<object>> Adapt(IServiceProvider services)
    {
        var translators = services.GetRequiredService<IEnumerable<ISubQueryTranslator<TypesenseFilter>>>().ToList();
        return translators.Select(translator => (ISubQueryTranslator<object>)new ObjectTranslator(translator, translators)).ToList();
    }

    // Rendered as if every field the filter names exists.
    protected override string Render(object translated) => ((TypesenseFilter)translated).Render(_ => true).Value.Expression ?? string.Empty;

    // Prefix filters only take string values, so a number or date fails instead of being formatted.
    public override async Task PrefixSubQuery_CommaDecimalCulture_SendsInvariantValue()
        => await SubQueryTranslationShouldFailAsync(new PrefixSubQuery { Field = "Name", Value = 3.5 });

    public override async Task PrefixPhraseSubQuery_CommaDecimalCulture_SendsInvariantValue()
        => await SubQueryTranslationShouldFailAsync(new PrefixPhraseSubQuery { Field = "Name", Value = 3.5 });

    public override async Task PrefixSubQuery_DateValue_SendsIsoDateInUtc()
        => await SubQueryTranslationShouldFailAsync(new PrefixSubQuery { Field = "Born", Value = Date });

    public override async Task PrefixPhraseSubQuery_DateValue_SendsIsoDateInUtc()
        => await SubQueryTranslationShouldFailAsync(new PrefixPhraseSubQuery { Field = "Born", Value = OffsetDate });

    // Dates are stored and compared as Unix milliseconds, so the filter carries the instant as a number.
    public override async Task TermSubQuery_DateValue_SendsIsoDateInUtc()
        => await ShouldRenderAsync(new TermSubQuery { Field = "Born", Value = OffsetDate }, $"d_Born:=[{OffsetDate.ToUnixTimeMilliseconds()}]");

    public override async Task TermsSubQuery_DateValue_SendsIsoDateInUtc()
        => await ShouldRenderAsync(new TermsSubQuery { Field = "Born", Value = [OffsetDate] }, $"d_Born:=[{OffsetDate.ToUnixTimeMilliseconds()}]");

    // The provider rejects every FuzzySubQuery, whatever its value; see FuzzyQueryShouldBeTranslatable.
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

    public override async Task StringRangeShouldBeTranslatable()
        => await SubQueryTranslationShouldFailAsync(new StringRangeSubQuery { Field = "Name", MinValue = "a", MaxValue = "m" });

    public override async Task LuceneSubQueryShouldBeTranslatable()
        => await SubQueryTranslationShouldFailAsync(new LuceneSubQuery { LuceneQuery = "Name:jane" });

    private async Task ShouldRenderAsync(ISearchSubQuery subQuery, string expected)
    {
        var result = await TranslateAsync(subQuery);
        result.IsSuccess.ShouldBeTrue(string.Join("; ", result.Errors.Select(error => error.Message)));
        Render(result.Value).ShouldBe(expected);
    }

    /// <summary>A translator as an <see cref="ISubQueryTranslator{T}"/> of <see cref="object"/>, translating nested queries with every translator.</summary>
    private sealed class ObjectTranslator(ISubQueryTranslator<TypesenseFilter> translator, IReadOnlyList<ISubQueryTranslator<TypesenseFilter>> all)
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
