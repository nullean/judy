using Nullean.Judy.Scoring;

namespace Nullean.Judy.Comparing;

/// <summary>One query that scored differently in the two runs.</summary>
/// <param name="Id">The query id.</param>
/// <param name="Q">The query text.</param>
/// <param name="Baseline">The baseline's value.</param>
/// <param name="Candidate">The candidate's value.</param>
/// <param name="RequestChanged">True when both runs recorded the request and it differed.</param>
public sealed record QueryDelta(string Id, string Q, double Baseline, double Candidate, bool RequestChanged)
{
	/// <summary>Candidate minus baseline.</summary>
	public double Delta => Candidate - Baseline;
}

/// <summary>A paired, per-query comparison of two runs of the same set on one metric.</summary>
public sealed class Comparison
{
	/// <summary>The metric compared, such as <c>ndcg@10</c>.</summary>
	public required string Metric { get; init; }

	/// <summary>The baseline run's target.</summary>
	public required string BaselineTarget { get; init; }

	/// <summary>The candidate run's target.</summary>
	public required string CandidateTarget { get; init; }

	/// <summary>How many queries both runs scored.</summary>
	public required int Paired { get; init; }

	/// <summary>The baseline's mean over the paired queries.</summary>
	public required double BaselineMean { get; init; }

	/// <summary>The candidate's mean over the paired queries.</summary>
	public required double CandidateMean { get; init; }

	/// <summary>Queries the candidate scored higher on.</summary>
	public required int Wins { get; init; }

	/// <summary>Queries scored the same.</summary>
	public required int Ties { get; init; }

	/// <summary>Queries the candidate scored lower on.</summary>
	public required int Losses { get; init; }

	/// <summary>The two-sided p-value of a paired randomization test on the mean difference. Null when there is nothing to test.</summary>
	public double? PValue { get; init; }

	/// <summary>Paired queries whose recorded search request differs: the query builder changed, not only the ranking.</summary>
	public required int RequestsChanged { get; init; }

	/// <summary>Queries only the baseline had, or only the candidate had, or that had no value in one run.</summary>
	public required int Unpaired { get; init; }

	/// <summary>Set when a run covered only some queries of its set (a filtered run). Only the queries both runs have are compared.</summary>
	public string? PartialWarning { get; init; }

	/// <summary>Both runs' label sets, when they differ: ranks computed on different labels are not comparable.</summary>
	public string? LabelsWarning { get; init; }

	/// <summary>
	/// Set when the two runs have judged different shares of their top results. Unjudged documents count as not relevant, so a
	/// run that surfaces documents nobody has judged (as semantic retrieval often does) is under-scored against one that does not.
	/// </summary>
	public string? JudgedWarning { get; init; }

	/// <summary>The biggest gains, largest first.</summary>
	public required IReadOnlyList<QueryDelta> Improved { get; init; }

	/// <summary>The biggest losses, largest first.</summary>
	public required IReadOnlyList<QueryDelta> Regressed { get; init; }

	/// <summary>Candidate mean minus baseline mean.</summary>
	public double MeanDelta => CandidateMean - BaselineMean;

	/// <summary>Compares two runs on a metric, pairing queries by id.</summary>
	/// <exception cref="InvalidOperationException">Neither run has the metric.</exception>
	public static Comparison Compute(ResultsData baseline, ResultsData candidate, string metric, int top = 5, int iterations = 10_000)
	{
		var candidateById = candidate.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
		List<QueryDelta> pairs = [];
		var unpaired = 0;
		foreach (var b in baseline.Items)
		{
			if (!candidateById.TryGetValue(b.Id, out var c) || !b.Metrics.TryGetValue(metric, out var bv) || !c.Metrics.TryGetValue(metric, out var cv))
			{
				unpaired++;
				continue;
			}

			var changed = b.RequestHash is not null && c.RequestHash is not null && b.RequestHash != c.RequestHash;
			pairs.Add(new QueryDelta(b.Id, b.Q, bv, cv, changed));
		}

		unpaired += candidate.Items.Count(c => baseline.Items.All(b => b.Id != c.Id));
		if (pairs.Count == 0 && !baseline.Scorecard.ContainsKey(metric) && !candidate.Scorecard.ContainsKey(metric))
			throw new InvalidOperationException($"Neither run has {metric}. Available: {string.Join(", ", baseline.Scorecard.Keys)}.");

		const double eps = 1e-9;
		var deltas = pairs.Select(p => p.Delta).ToList();
		return new Comparison
		{
			Metric = metric,
			BaselineTarget = baseline.Target,
			CandidateTarget = candidate.Target,
			Paired = pairs.Count,
			BaselineMean = pairs.Count == 0 ? 0 : pairs.Average(p => p.Baseline),
			CandidateMean = pairs.Count == 0 ? 0 : pairs.Average(p => p.Candidate),
			Wins = pairs.Count(p => p.Delta > eps),
			Ties = pairs.Count(p => Math.Abs(p.Delta) <= eps),
			Losses = pairs.Count(p => p.Delta < -eps),
			PValue = pairs.Count == 0 ? null : RandomizationTest(deltas, iterations),
			RequestsChanged = pairs.Count(p => p.RequestChanged),
			Unpaired = unpaired,
			JudgedWarning = JudgedGap(baseline, candidate),
			PartialWarning = PartialNote(baseline, candidate),
			LabelsWarning = baseline.Labels == candidate.Labels
				? null
				: $"the runs used different labels ({baseline.Labels} vs {candidate.Labels}); the numbers are not comparable",
			Improved = [.. pairs.Where(p => p.Delta > eps).OrderByDescending(p => p.Delta).ThenBy(p => p.Id, StringComparer.Ordinal).Take(top)],
			Regressed = [.. pairs.Where(p => p.Delta < -eps).OrderBy(p => p.Delta).ThenBy(p => p.Id, StringComparer.Ordinal).Take(top)],
		};
	}

	private static string? PartialNote(ResultsData baseline, ResultsData candidate)
	{
		var partial = new List<string>();
		if (baseline.Partial)
			partial.Add($"the baseline ({baseline.Items.Count} queries)");
		if (candidate.Partial)
			partial.Add($"the candidate ({candidate.Items.Count} queries)");
		return partial.Count == 0
			? null
			: $"{string.Join(" and ", partial)} {(partial.Count == 1 ? "is a partial run" : "are partial runs")}, made with a filter; only the queries both runs have are compared, so the means are not those of the whole set";
	}

	private static string? JudgedGap(ResultsData baseline, ResultsData candidate)
	{
		var key = baseline.Scorecard.Keys.FirstOrDefault(k => k.StartsWith("judged@", StringComparison.Ordinal));
		if (key is null)
			return null;
		var candidateById = candidate.Items.ToDictionary(i => i.Id, StringComparer.Ordinal);
		List<(double B, double C)> pairs = [];
		foreach (var b in baseline.Items)
		{
			if (b.Metrics.TryGetValue(key, out var bv) && candidateById.TryGetValue(b.Id, out var c) && c.Metrics.TryGetValue(key, out var cv))
				pairs.Add((bv, cv));
		}

		if (pairs.Count == 0)
			return null;
		var bm = pairs.Average(p => p.B);
		var cm = pairs.Average(p => p.C);
		return Math.Abs(bm - cm) < JudgedGapThreshold
			? null
			: $"{key} is {bm:0%} for the baseline and {cm:0%} for the candidate: the side with fewer judged results is under-scored, because unjudged documents count as not relevant. Run 'judy judge' to label them, then compare again";
	}

	private const double JudgedGapThreshold = 0.10;

	/// <summary>
	/// Two-sided paired randomization (sign-flip) test of the mean of <paramref name="deltas"/> against zero. With up to
	/// 16 pairs every sign pattern is tried; with more, <paramref name="iterations"/> random ones from a fixed seed, so
	/// the answer is the same on every run.
	/// </summary>
	public static double RandomizationTest(IReadOnlyList<double> deltas, int iterations = 10_000)
	{
		var n = deltas.Count;
		var observed = Math.Abs(deltas.Sum());
		if (n == 0 || (observed <= 1e-12 && deltas.All(d => Math.Abs(d) <= 1e-12)))
			return 1;

		var atLeast = 0L;
		long total;
		if (n <= 16)
		{
			total = 1L << n;
			for (long mask = 0; mask < total; mask++)
			{
				var sum = 0.0;
				for (var i = 0; i < n; i++)
					sum += ((mask >> i) & 1) == 1 ? -deltas[i] : deltas[i];
				if (Math.Abs(sum) >= observed - 1e-12)
					atLeast++;
			}

			return (double)atLeast / total;
		}

		ulong state = 0x9E3779B97F4A7C15;
		for (var it = 0; it < iterations; it++)
		{
			var sum = 0.0;
			ulong bits = 0;
			for (var i = 0; i < n; i++)
			{
				if (i % 64 == 0)
				{
					state ^= state << 13;
					state ^= state >> 7;
					state ^= state << 17;
					bits = state;
				}

				sum += ((bits >> (i % 64)) & 1) == 1 ? -deltas[i] : deltas[i];
			}

			if (Math.Abs(sum) >= observed - 1e-12)
				atLeast++;
		}

		// count the observed arrangement itself, so the estimate is never zero
		return (double)(atLeast + 1) / (iterations + 1);
	}
}
