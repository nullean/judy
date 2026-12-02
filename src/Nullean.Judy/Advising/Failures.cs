using Nullean.Judy.Model;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Advising;

/// <summary>A document the engine returned, as the advisor sees it.</summary>
public sealed record FailedHit(int Rank, string Mark, string Id, string? Title, string? Snippet);

/// <summary>A document judged relevant that is not in the returned top k.</summary>
/// <param name="Id">The judged id.</param>
/// <param name="Grade">Its grade.</param>
/// <param name="Title">Its title, when the target could look it up.</param>
/// <param name="Snippet">Its text, when the target could look it up.</param>
/// <param name="InIndex">Whether a lookup found it: null when the target cannot look documents up.</param>
public sealed record MissingDoc(string Id, int Grade, string? Title, string? Snippet, bool? InIndex);

/// <summary>A query that did not get its best documents on top.</summary>
/// <param name="Id">The query id.</param>
/// <param name="Q">The query text.</param>
/// <param name="Intent">What the searcher wants, when the set says.</param>
/// <param name="Score">The query's value of the metric.</param>
/// <param name="FirstRelevantRank">The rank of the first relevant document, when there is one.</param>
/// <param name="RequestJson">The request judy sent.</param>
/// <param name="Hits">The returned top k.</param>
/// <param name="Missing">The best relevant documents that were not returned, at most <see cref="FailureSelector.MaxMissing"/>.</param>
/// <param name="MissingOmitted">How many more relevant documents were not returned and are not listed.</param>
public sealed record FailedQuery(
	string Id,
	string Q,
	string? Intent,
	double Score,
	int? FirstRelevantRank,
	string? RequestJson,
	IReadOnlyList<FailedHit> Hits,
	IReadOnlyList<MissingDoc> Missing,
	int MissingOmitted = 0
);

/// <summary>Picks the queries worth looking at.</summary>
public static class FailureSelector
{
	/// <summary>
	/// The most relevant-but-not-returned documents listed for one query. A query can have hundreds (WANDS has up to a few hundred per
	/// query), each with a text snippet, which would put the prompt far past any model's limit.
	/// </summary>
	public const int MaxMissing = 10;

	/// <summary>The worst scorable queries by <paramref name="metric"/>, below a perfect score, worst first.</summary>
	/// <param name="card">The scorecard of a run.</param>
	/// <param name="set">The judgement set.</param>
	/// <param name="normalizer">How ids are normalised.</param>
	/// <param name="metric">The metric to rank by, such as <c>ndcg@10</c>.</param>
	/// <param name="max">The most queries to return.</param>
	/// <param name="only">When set, only these query ids are considered (the training part of a split).</param>
	public static IReadOnlyList<FailedQuery> Pick(
		Scorecard card,
		JudgementSet set,
		IdNormalizer normalizer,
		string metric,
		int max,
		IReadOnlySet<string>? only = null
	)
	{
		var byId = set.Queries.ToDictionary(q => q.Id, StringComparer.Ordinal);
		List<FailedQuery> picked = [];
		foreach (var score in card
			.Queries
			.Where(
				s => s.Scorable && s.Run.Error is null && s.Metrics.TryGetValue(metric, out var m) && m < 1 - 1e-9 &&
					(only is null || only.Contains(s.Run.Query.Id))
			)
			.OrderBy(s => s.Metrics[metric])
			.ThenBy(s => s.Run.Query.Id, StringComparer.Ordinal)
			.Take(max))
		{
			var query = byId[score.Run.Query.Id];
			var top = score.Run.Hits.Take(set.K).ToList();
			var shown = top.Select((h, i) => new FailedHit(i + 1, i < score.Marks.Count ? score.Marks[i] : "?", h.Id, h.Title, Clip(h.Text))).ToList();
			var present = top.Select(h => h.Id).ToHashSet(StringComparer.Ordinal);
			var missing = query
				.Ratings
				.Where(r => r.Value >= set.Threshold && !present.Contains(normalizer.Normalize(r.Key)))
				.OrderByDescending(r => r.Value)
				.ThenBy(r => r.Key, StringComparer.Ordinal)
				.Select(r => new MissingDoc(r.Key, r.Value, null, null, null))
				.ToList();
			picked.Add(
				new FailedQuery(
					query.Id,
					query.Q,
					query.Intent,
					score.Metrics[metric],
					score.FirstRelevantRank,
					score.Run.RequestJson,
					shown,
					[.. missing.Take(MaxMissing)],
					Math.Max(0, missing.Count - MaxMissing)
				)
			);
		}

		return picked;
	}

	/// <summary>Collapses whitespace and cuts text to a length that fits in a prompt.</summary>
	public static string? Clip(string? text, int max = 400)
	{
		if (string.IsNullOrWhiteSpace(text))
			return null;
		var t = text.ReplaceLineEndings(" ").Trim();
		return t.Length <= max ? t : t[..max] + "...";
	}
}

/// <summary>Splits a set into the queries an advisor may look at and the ones it may not, so improvements can be checked on unseen queries.</summary>
public static class HoldoutSplit
{
	/// <summary>
	/// Puts about <paramref name="fraction"/> of the ids in the holdout, chosen by a hash of each id so the split is the same on every run.
	/// With fewer than four ids there is no holdout.
	/// </summary>
	public static (IReadOnlySet<string> Train, IReadOnlySet<string> Holdout) Split(IEnumerable<string> ids, double fraction)
	{
		var all = ids.Distinct(StringComparer.Ordinal).ToList();
		var count = all.Count < 4 || fraction <= 0 ? 0 : Math.Clamp((int)Math.Round(all.Count * fraction), 1, all.Count - 1);
		var ordered = all.OrderBy(
			id => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(id))),
			StringComparer.Ordinal
		).ToList();
		var holdout = ordered.Take(count).ToHashSet(StringComparer.Ordinal);
		return (all.Where(id => !holdout.Contains(id)).ToHashSet(StringComparer.Ordinal), holdout);
	}
}
