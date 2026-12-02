namespace Nullean.Judy.Metrics;

/// <summary>
/// Ranking metrics as pure functions. A ranking is the grades of the returned documents in rank order, with null for a
/// document nobody has judged (which counts as not relevant). The pool is every grade known for the query, judged
/// documents the engine did not return included: it defines how many relevant documents exist and the ideal ordering.
/// </summary>
public static class RankingMetrics
{
	/// <summary>The default smallest grade that counts as relevant for the binary metrics.</summary>
	public const int DefaultThreshold = 1;

	/// <summary>The default highest grade, used by ERR to turn a grade into a probability of satisfying the user.</summary>
	public const int DefaultMaxGrade = 3;

	/// <summary>
	/// Computes one metric for one query, or null when it is undefined for the query: recall, nDCG and ERR have no meaning
	/// when the pool holds nothing relevant.
	/// </summary>
	public static double? Compute(
		MetricSpec spec,
		IReadOnlyList<int?> ranking,
		IReadOnlyCollection<int> pool,
		int threshold = DefaultThreshold,
		int maxGrade = DefaultMaxGrade
	) => spec.Kind switch
	{
		MetricKind.Success => Success(ranking, spec.K, threshold),
		MetricKind.Precision => Precision(ranking, spec.K, threshold),
		MetricKind.Recall => Recall(ranking, pool, spec.K, threshold),
		MetricKind.Mrr => ReciprocalRank(ranking, spec.K, threshold),
		MetricKind.Ndcg => Ndcg(ranking, pool, spec.K),
		MetricKind.Err => Err(ranking, pool, spec.K, maxGrade, threshold),
		_ => Judged(ranking, spec.K),
	};

	/// <summary>1 if any of the first k documents is relevant, else 0.</summary>
	public static double Success(IReadOnlyList<int?> ranking, int k, int threshold = DefaultThreshold)
	{
		for (var i = 0; i < Math.Min(k, ranking.Count); i++)
		{
			if (ranking[i] >= threshold)
				return 1;
		}

		return 0;
	}

	/// <summary>Relevant documents in the first k, divided by k.</summary>
	public static double Precision(IReadOnlyList<int?> ranking, int k, int threshold = DefaultThreshold)
	{
		var relevant = 0;
		for (var i = 0; i < Math.Min(k, ranking.Count); i++)
		{
			if (ranking[i] >= threshold)
				relevant++;
		}

		return (double)relevant / k;
	}

	/// <summary>Relevant documents in the first k, divided by all relevant documents in the pool; null when there are none.</summary>
	public static double? Recall(IReadOnlyList<int?> ranking, IReadOnlyCollection<int> pool, int k, int threshold = DefaultThreshold)
	{
		var total = pool.Count(g => g >= threshold);
		if (total == 0)
			return null;
		var found = 0;
		for (var i = 0; i < Math.Min(k, ranking.Count); i++)
		{
			if (ranking[i] >= threshold)
				found++;
		}

		return (double)found / total;
	}

	/// <summary>1 / rank of the first relevant document within the first k, else 0.</summary>
	public static double ReciprocalRank(IReadOnlyList<int?> ranking, int k, int threshold = DefaultThreshold)
	{
		for (var i = 0; i < Math.Min(k, ranking.Count); i++)
		{
			if (ranking[i] >= threshold)
				return 1.0 / (i + 1);
		}

		return 0;
	}

	/// <summary>
	/// DCG@k over the returned ranking with gain 2^grade - 1 and discount 1 / log2(rank + 1), divided by the DCG of the
	/// ideal ordering of the whole pool; null when the ideal DCG is zero.
	/// </summary>
	public static double? Ndcg(IReadOnlyList<int?> ranking, IReadOnlyCollection<int> pool, int k)
	{
		var ideal = pool.Where(g => g > 0).OrderByDescending(g => g).Take(k).Select(g => (int?)g).ToList();
		var idcg = Dcg(ideal, k);
		if (idcg <= 0)
			return null;
		return Dcg(ranking, k) / idcg;
	}

	/// <summary>DCG@k with gain 2^grade - 1; an unjudged document gains nothing.</summary>
	public static double Dcg(IReadOnlyList<int?> ranking, int k)
	{
		var sum = 0.0;
		for (var i = 0; i < Math.Min(k, ranking.Count); i++)
		{
			var grade = ranking[i] ?? 0;
			if (grade <= 0)
				continue;
			sum += (Math.Pow(2, grade) - 1) / Math.Log2(i + 2);
		}

		return sum;
	}

	/// <summary>
	/// Expected reciprocal rank: the user reads down the list and stops at a document with probability
	/// (2^grade - 1) / 2^maxGrade; the metric is the expected 1 / rank of the stopping point. Null when nothing in the pool is relevant.
	/// </summary>
	public static double? Err(
		IReadOnlyList<int?> ranking,
		IReadOnlyCollection<int> pool,
		int k,
		int maxGrade = DefaultMaxGrade,
		int threshold = DefaultThreshold
	)
	{
		if (!pool.Any(g => g >= threshold))
			return null;
		var notYetSatisfied = 1.0;
		var sum = 0.0;
		for (var i = 0; i < Math.Min(k, ranking.Count); i++)
		{
			var grade = Math.Clamp(ranking[i] ?? 0, 0, maxGrade);
			var stop = (Math.Pow(2, grade) - 1) / Math.Pow(2, maxGrade);
			sum += notYetSatisfied * stop / (i + 1);
			notYetSatisfied *= 1 - stop;
		}

		return sum;
	}

	/// <summary>The share of the first k positions that carries a judgement; an engine that returns fewer than k is penalised.</summary>
	public static double Judged(IReadOnlyList<int?> ranking, int k)
	{
		var judged = 0;
		for (var i = 0; i < Math.Min(k, ranking.Count); i++)
		{
			if (ranking[i] is not null)
				judged++;
		}

		return (double)judged / k;
	}
}
