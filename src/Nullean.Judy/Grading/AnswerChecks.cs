using Nullean.Judy.Model;

namespace Nullean.Judy.Grading;

/// <summary>An answer gate and whether the answers met it.</summary>
/// <param name="Gate">The gate.</param>
/// <param name="Actual">The mean the answers reached, or null when no query defines the metric.</param>
/// <param name="Passed">True when <paramref name="Actual"/> reaches the minimum.</param>
public sealed record AnswerGateResult(AnswerGate Gate, double? Actual, bool Passed);

/// <summary>
/// The checks on recorded answers that need no model, as pure functions of the set and the answers. Document ids pass through the
/// same <see cref="IdNormalizer"/> as the judgements.
/// </summary>
public static class AnswerChecks
{
	/// <summary>
	/// Checks the answer of each query of <paramref name="set"/>. A query with no answer entry, or an entry with an error, is an error item and
	/// counts in no mean. Entries for queries that the set does not have are listed in <see cref="GradeResults.Ignored"/>.
	/// </summary>
	/// <param name="set">The judgement set, or a subset of it.</param>
	/// <param name="answers">The recorded answers.</param>
	/// <param name="normalizer">The id normalisation of the configuration, or <see cref="IdNormalizer.None"/>.</param>
	/// <param name="partial">True when <paramref name="set"/> is a subset the caller chose.</param>
	public static GradeResults Evaluate(JudgementSet set, AnswerSet answers, IdNormalizer normalizer, bool partial = false)
	{
		var byQuery = new Dictionary<string, AnswerEntry>(StringComparer.Ordinal);
		foreach (var entry in answers.Answers)
			byQuery[entry.Query] = entry;
		var known = set.Queries.Select(q => q.Id).ToHashSet(StringComparer.Ordinal);

		var items = new List<GradeItem>();
		foreach (var query in set.Queries)
		{
			var tags = QueryFilter.TagsOf(query);
			if (!byQuery.TryGetValue(query.Id, out var entry))
				items.Add(new GradeItem(query.Id, query.Q, tags, Empty, [], [], "no answer recorded"));
			else if (entry.Error is not null)
				items.Add(new GradeItem(query.Id, query.Q, tags, Empty, [], [], entry.Error));
			else
				items.Add(Check(set, query, entry, tags, normalizer));
		}

		var byTag = new List<KeyValuePair<string, IReadOnlyDictionary<string, double>>>();
		foreach (var tag in items.SelectMany(i => i.Tags).Distinct(StringComparer.Ordinal))
			byTag.Add(new(tag, Mean(items.Where(i => i.Tags.Contains(tag, StringComparer.Ordinal)))));

		return new GradeResults
		{
			Set = set.Name,
			Target = answers.Target,
			Model = answers.Model,
			Queries = items.Count,
			Errors = items.Count(i => i.Error is not null),
			Partial = partial,
			Scorecard = Mean(items),
			ByTag = byTag,
			Items = items,
			Ignored = [.. answers.Answers.Select(a => a.Query).Where(id => !known.Contains(id)).Distinct(StringComparer.Ordinal)],
		};
	}

	/// <summary>The gates of <paramref name="set"/> that apply to <paramref name="target"/>, evaluated against the overall means. Ranking gates are not looked at.</summary>
	public static IReadOnlyList<AnswerGateResult> EvaluateGates(JudgementSet set, GradeResults results, string target)
	{
		var list = new List<AnswerGateResult>();
		foreach (var gate in set.AnswerGates.Where(g => g.Target == "*" || g.Target == target))
		{
			double? actual = results.Scorecard.TryGetValue(gate.Metric, out var v) ? v : null;
			list.Add(new AnswerGateResult(gate, actual, actual is { } a && a + 1e-12 >= gate.Min));
		}

		return list;
	}

	private static readonly IReadOnlyDictionary<string, double> Empty = new Dictionary<string, double>();

	private static GradeItem Check(JudgementSet set, JudgedQuery query, AnswerEntry entry, IReadOnlyList<string> tags, IdNormalizer normalizer)
	{
		var context = entry.Context.Select(p => normalizer.Normalize(p.Id)).ToHashSet(StringComparer.Ordinal);

		// the last rating of a normalised id wins, as in the label book
		var grades = new Dictionary<string, int>(StringComparer.Ordinal);
		foreach (var (doc, grade) in query.Ratings)
			grades[normalizer.Normalize(doc)] = grade;
		var relevant = grades.Where(g => g.Value >= set.Threshold).Select(g => g.Key).ToList();
		var missing = relevant.Where(id => !context.Contains(id)).ToList();

		var cited = entry.Citations.Select(normalizer.Normalize).Distinct(StringComparer.Ordinal).ToList();
		var bad = cited.Where(id => !context.Contains(id)).ToList();

		var metrics = new Dictionary<string, double>(StringComparer.Ordinal);
		if (relevant.Count > 0)
			metrics[AnswerMetrics.Recall] = (relevant.Count - missing.Count) / (double)relevant.Count;
		if (cited.Count > 0)
			metrics[AnswerMetrics.Citations] = bad.Count == 0 ? 1 : 0;
		return new GradeItem(query.Id, query.Q, tags, metrics, missing, bad, null);
	}

	private static Dictionary<string, double> Mean(IEnumerable<GradeItem> items)
	{
		var graded = items.Where(i => i.Error is null).ToList();
		var means = new Dictionary<string, double>(StringComparer.Ordinal);
		foreach (var metric in AnswerMetrics.All)
		{
			var values = graded.Where(i => i.Metrics.ContainsKey(metric)).Select(i => i.Metrics[metric]).ToList();
			if (values.Count > 0)
				means[metric] = values.Average();
		}

		return means;
	}
}
