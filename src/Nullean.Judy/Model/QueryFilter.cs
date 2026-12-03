using Nullean.Judy.Modes;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Model;

/// <summary>
/// Picks some queries of a judgement set to run. The parts combine with AND: a query must have one of the ids, carry every positive tag,
/// carry none of the <c>!</c> tags, and be in the failed set. A part that is not given selects everything.
/// </summary>
public sealed class QueryFilter
{
	private static readonly string[] RunTags = [$"mode:{QueryModes.Lexical}", $"mode:{QueryModes.Semantic}", $"mode:{QueryModes.Hybrid}"];

	/// <summary>The query ids; a query needs to have one of them. Empty selects every id.</summary>
	public IReadOnlyList<string> Ids { get; init; } = [];

	/// <summary>The tags. A plain tag must be present, a tag starting with <c>!</c> must be absent. Empty selects every query.</summary>
	public IReadOnlyList<string> Tags { get; init; } = [];

	/// <summary>The ids of queries that failed in an earlier run; a query needs to be one of them. Null selects every query. Ids that are not in the set are ignored.</summary>
	public IReadOnlySet<string>? FailedIds { get; init; }

	/// <summary>True when the filter selects every query.</summary>
	public bool IsEmpty => Ids.Count == 0 && Tags.Count == 0 && FailedIds is null;

	/// <summary>The tags a filter can see on a query: its own <c>tags</c> and its <c>words:1|2|3+</c> group. <c>mode:</c> tags depend on the run, so they are not here.</summary>
	public static IReadOnlyList<string> TagsOf(JudgedQuery query) => [.. query.Tags.Append(QueryModes.WordsTag(query.Q)).Distinct(StringComparer.Ordinal)];

	/// <summary>
	/// The ids of the queries that failed in a run: the search errored, the first relevant result missed the required rank, or the query has no
	/// required rank and no relevant result came back. A query with nothing judged relevant did not fail: with a required rank it is not
	/// checked, and without one no result could be relevant. This is a pure function of the items.
	/// </summary>
	public static IReadOnlyList<string> FailedIn(IEnumerable<ResultItem> items)
	{
		List<string> failed = [];
		foreach (var item in items)
		{
			if (item.Error is not null)
			{
				failed.Add(item.Id);
				continue;
			}

			// nothing judged relevant: judy records no metrics for the query, or marks it unjudged when it has a required rank
			if (item.Unjudged || item.Metrics.Count == 0)
				continue;
			var missed = item.RequiredRank is { } required ? item.FirstRelevantRank is not { } found || found > required : item.FirstRelevantRank is null;
			if (missed)
				failed.Add(item.Id);
		}

		return failed;
	}

	/// <summary>Whether a query passes the filter.</summary>
	public bool Matches(JudgedQuery query)
	{
		if (Ids.Count > 0 && !Ids.Contains(query.Id, StringComparer.Ordinal))
			return false;
		if (FailedIds is not null && !FailedIds.Contains(query.Id))
			return false;
		var own = TagsOf(query);
		foreach (var tag in Tags)
		{
			if (tag.StartsWith('!') ? own.Contains(tag[1..], StringComparer.Ordinal) : !own.Contains(tag, StringComparer.Ordinal))
				return false;
		}

		return true;
	}

	/// <summary>Checks the ids and tags against a set, and returns the set with only the queries that pass.</summary>
	/// <exception cref="FormatException">An id or tag is not in the set, a tag names a run-dependent <c>mode:</c> group, or no query passes.</exception>
	public JudgementSet Apply(JudgementSet set)
	{
		var knownIds = set.Queries.Select(q => q.Id).ToHashSet(StringComparer.Ordinal);
		var unknownIds = Ids.Where(i => !knownIds.Contains(i)).Distinct(StringComparer.Ordinal).ToList();
		if (unknownIds.Count > 0)
			throw new FormatException(
				$"--query names {(unknownIds.Count == 1 ? "an id" : "ids")} that {(unknownIds.Count == 1 ? "is" : "are")} not in the set: {string.Join(", ", unknownIds)}."
			);

		var names = Tags.Select(t => t.StartsWith('!') ? t[1..] : t).ToList();
		var runTags = names.Where(n => RunTags.Contains(n, StringComparer.Ordinal)).Distinct(StringComparer.Ordinal).ToList();
		if (runTags.Count > 0)
			throw new FormatException(
				$"--tag cannot select {string.Join(", ", runTags)}: the mode of a query depends on the run, not on the set. Use the tags of the set or words:1, words:2 or words:3+."
			);

		var knownTags = set.Queries.SelectMany(TagsOf).ToHashSet(StringComparer.Ordinal);
		var unknownTags = names.Where(n => !knownTags.Contains(n)).Distinct(StringComparer.Ordinal).ToList();
		if (unknownTags.Count > 0)
			throw new FormatException(
				$"--tag names {(unknownTags.Count == 1 ? "a tag" : "tags")} that no query in the set has: {string.Join(", ", unknownTags)}. The tags are {string.Join(", ", knownTags.Order(StringComparer.Ordinal))}."
			);

		var subset = set.Subset(Matches);
		if (subset.Queries.Count == 0)
			throw new FormatException("No query in the set matches the --query, --tag and --failed options together.");
		return subset;
	}
}
