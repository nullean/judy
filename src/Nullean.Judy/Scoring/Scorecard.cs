using Nullean.Judy.Metrics;
using Nullean.Judy.Model;
using Nullean.Judy.Modes;
using Nullean.Judy.Running;

namespace Nullean.Judy.Scoring;

/// <summary>One query scored.</summary>
/// <param name="Run">What the target returned.</param>
/// <param name="Marks">Each returned document as <c>grade id</c>, <c>~grade id</c> for an unreviewed LLM label or <c>? id</c> for an unjudged one.</param>
/// <param name="Metrics">The metrics that are defined for the query, by name.</param>
/// <param name="FirstRelevantRank">The 1-based rank of the first relevant document within k, or null.</param>
/// <param name="Scorable">False when nothing relevant is known for the query, so it counts in no average.</param>
/// <param name="RequiredRank">The rank the first relevant document must reach: the query's own, else the set's. Null when the query is not checked.</param>
public sealed record QueryScore(
	QueryRun Run,
	IReadOnlyList<string> Marks,
	IReadOnlyDictionary<string, double> Metrics,
	int? FirstRelevantRank,
	bool Scorable,
	int? RequiredRank = null
);

/// <summary>Means over a group of queries.</summary>
/// <param name="Queries">How many queries went into the means.</param>
/// <param name="Means">Metric name to mean.</param>
public sealed record GroupScore(int Queries, IReadOnlyDictionary<string, double> Means);

/// <summary>A set's run, scored.</summary>
public sealed class Scorecard
{
	/// <summary>The metrics reported, in order.</summary>
	public required IReadOnlyList<MetricSpec> Metrics { get; init; }

	/// <summary>Every query, in set order.</summary>
	public required IReadOnlyList<QueryScore> Queries { get; init; }

	/// <summary>The means over scorable queries.</summary>
	public required GroupScore Overall { get; init; }

	/// <summary>The means per tag, in first-seen order.</summary>
	public required IReadOnlyList<KeyValuePair<string, GroupScore>> ByTag { get; init; }

	/// <summary>Queries with nothing relevant known, left out of every mean.</summary>
	public int Unscorable => Queries.Count(q => !q.Scorable);

	/// <summary>Queries whose search failed.</summary>
	public int Errors => Queries.Count(q => q.Run.Error is not null);

	/// <summary>Scores a run against the labels in force.</summary>
	public static Scorecard Compute(JudgementSet set, RunResult run, LabelBook labels)
	{
		var metrics = set.EffectiveMetrics;
		var scores = new List<QueryScore>();
		foreach (var queryRun in run.Queries)
		{
			var id = queryRun.Query.Id;
			var ranking = queryRun.Hits.Select(h => labels.Get(id, h.Id)?.Grade).ToList();
			var pool = labels.Pool(id);
			var scorable = pool.Any(g => g >= set.Threshold);
			Dictionary<string, double> values = [with(StringComparer.Ordinal)];
			if (scorable)
			{
				foreach (var metric in metrics)
				{
					if (RankingMetrics.Compute(metric, ranking, pool, set.Threshold, set.MaxGrade) is { } value)
						values[metric.Name] = value;
				}
			}

			int? first = null;
			for (var i = 0; i < Math.Min(run.K, ranking.Count); i++)
			{
				if (ranking[i] >= set.Threshold)
				{
					first = i + 1;
					break;
				}
			}

			var marks = queryRun.Hits.Select(h => Mark(labels.Get(id, h.Id), h.Id)).ToList();
			scores.Add(new QueryScore(queryRun, marks, values, first, scorable, queryRun.Query.RequiredRank ?? set.RequiredRank));
		}

		var byTag = new List<KeyValuePair<string, GroupScore>>();
		var tagged = scores.Select(s => (Score: s, Tags: TagsOf(s.Run))).ToList();
		foreach (var tag in tagged.SelectMany(t => t.Tags).Distinct(StringComparer.Ordinal))
			byTag.Add(new(tag, Mean(metrics, tagged.Where(t => t.Tags.Contains(tag)).Select(t => t.Score))));

		return new Scorecard { Metrics = metrics, Queries = scores, Overall = Mean(metrics, scores), ByTag = byTag, };
	}

	/// <summary>
	/// The groups a query is reported in: the tags the set gives it, <c>words:1</c>, <c>words:2</c> or <c>words:3+</c> from its text, and
	/// <c>mode:lexical</c>, <c>mode:semantic</c> or <c>mode:hybrid</c> when the run knows how it was retrieved.
	/// </summary>
	public static IReadOnlyList<string> TagsOf(QueryRun run)
	{
		List<string> tags = [.. run.Query.Tags];
		tags.Add(QueryModes.WordsTag(run.Query.Q));
		if (run.Mode is { } mode && mode != QueryModes.Unknown)
			tags.Add("mode:" + mode);
		return [.. tags.Distinct(StringComparer.Ordinal)];
	}

	/// <summary>The gates of <paramref name="set"/> that apply to <paramref name="target"/>, evaluated against the overall means.</summary>
	public IReadOnlyList<GateResult> Evaluate(JudgementSet set, string target)
	{
		var results = new List<GateResult>();
		foreach (var gate in set.Gates.Where(g => g.Target == "*" || g.Target == target))
		{
			double? actual = Overall.Means.TryGetValue(gate.Metric.Name, out var v) ? v : null;
			results.Add(new GateResult(gate, actual, actual is { } a && a + 1e-12 >= gate.Min));
		}

		return results;
	}

	/// <summary>Checks each query against its required rank, using the same first relevant rank the results file records.</summary>
	public RequiredRankResult EvaluateRequiredRanks() =>
		RequiredRankResult.Evaluate(
			Queries.Select(
				q => new ResultItem(
					q.Run.Query.Id,
					q.Run.Query.Q,
					null,
					q.Run.Error,
					q.FirstRelevantRank,
					q.Metrics,
					q.Marks,
					RequiredRank: q.RequiredRank,
					Unjudged: q.RequiredRank is not null && !q.Scorable
				)
			)
		);

	private static GroupScore Mean(IReadOnlyList<MetricSpec> metrics, IEnumerable<QueryScore> scores)
	{
		var scorable = scores.Where(s => s.Scorable).ToList();
		Dictionary<string, double> means = [with(StringComparer.Ordinal)];
		foreach (var metric in metrics)
		{
			var values = scorable.Where(s => s.Metrics.ContainsKey(metric.Name)).Select(s => s.Metrics[metric.Name]).ToList();
			if (values.Count > 0)
				means[metric.Name] = values.Average();
		}

		return new GroupScore(scorable.Count, means);
	}

	private static string Mark(Label? label, string id) => label switch
	{
		null => $"? {id}",
		{ Source: LabelSource.Llm } l => $"~{l.Grade} {id}",
		{ } l => $"{l.Grade} {id}",
	};
}

/// <summary>A gate and whether the run met it.</summary>
/// <param name="Gate">The gate.</param>
/// <param name="Actual">The mean the run reached, or null when the metric is undefined.</param>
/// <param name="Passed">True when <paramref name="Actual"/> reaches the minimum.</param>
public sealed record GateResult(Gate Gate, double? Actual, bool Passed);
