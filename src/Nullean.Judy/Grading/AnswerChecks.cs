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
	/// <param name="grades">The model grades in force, or null for the checks that need no model. With a book, <c>facts</c>, <c>clean</c>, <c>abstain</c>, <c>grounded</c> and <c>cited</c> are added, and an item with no grade is listed as ungraded and counts in no mean of that metric.</param>
	public static GradeResults Evaluate(JudgementSet set, AnswerSet answers, IdNormalizer normalizer, bool partial = false, GradeBook? grades = null)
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
				items.Add(Check(set, query, entry, tags, normalizer, grades));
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
			// a mean over some of the queries says nothing about the gate, so a metric with ungraded queries has no value
			double? actual = results.Scorecard.TryGetValue(gate.Metric, out var v) && !results.Incomplete.Contains(gate.Metric, StringComparer.Ordinal)
				? v
				: null;
			list.Add(new AnswerGateResult(gate, actual, actual is { } a && a + 1e-12 >= gate.Min));
		}

		return list;
	}

	private static readonly IReadOnlyDictionary<string, double> Empty = new Dictionary<string, double>();

	private static GradeItem Check(JudgementSet set, JudgedQuery query, AnswerEntry entry, IReadOnlyList<string> tags, IdNormalizer normalizer, GradeBook? book)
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
		if (book is null)
			return new GradeItem(query.Id, query.Q, tags, metrics, missing, bad, null);

		List<string> missingFacts = [];
		List<string> claims = [];
		List<string> ungraded = [];
		List<string> unsupported = [];
		bool? declined = null;
		bool? grounded = null;
		foreach (var check in GradeChecks.All)
		{
			var items = AnswerGradeRunner.ItemsOf(query, check, entry, normalizer);
			if (items.Count == 0)
				continue;
			var found = items.Select(i => (Item: i, Entry: book.Get(query.Id, check, i))).ToList();
			if (found.Any(f => f.Entry is null))
			{
				ungraded.Add(check);
				continue;
			}

			var failed = found.Where(f => !f.Entry!.Pass).Select(f => f.Item).ToList();
			switch (check)
			{
				case GradeChecks.Facts:
					metrics[AnswerMetrics.Facts] = (items.Count - failed.Count) / (double)items.Count;
					missingFacts = failed;
					break;
				case GradeChecks.Clean:
					metrics[AnswerMetrics.Clean] = failed.Count == 0 ? 1 : 0;
					claims = failed;
					break;
				case GradeChecks.Grounded:
					metrics[AnswerMetrics.Grounded] = failed.Count == 0 ? 1 : 0;
					grounded = failed.Count == 0;
					break;
				case GradeChecks.Cited:
					metrics[AnswerMetrics.Cited] = (items.Count - failed.Count) / (double)items.Count;
					unsupported = failed;
					break;
				default:
					metrics[AnswerMetrics.Abstain] = failed.Count == 0 ? 1 : 0;
					declined = found[0].Entry!.Pass;
					break;
			}
		}

		return new GradeItem(query.Id, query.Q, tags, metrics, missing, bad, null, missingFacts, claims, declined, ungraded, grounded, unsupported);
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
