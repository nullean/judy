using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Metrics;

namespace Nullean.Judy.Tests;

public class MetricsTests
{
	// Worked by hand. Exponential gain 2^g - 1, discount log2(rank + 1), for grades 3,2,3,0,1,2:
	//   DCG   = 7/1 + 3/1.58496 + 7/2 + 0 + 1/2.58496 + 3/2.80735 = 13.84826
	//   ideal = 3,3,2,2,1,0 = 7 + 7/1.58496 + 3/2 + 3/2.32193 + 1/2.58496 = 14.59530
	private static readonly int?[] Ranking = [3, 2, 3, 0, 1, 2];
	private static readonly int[] Pool = [3, 2, 3, 0, 1, 2];

	[Test]
	public void Ndcg_matches_the_hand_computed_value() => RankingMetrics.Ndcg(Ranking, Pool, 6).Should().BeApproximately(13.84826 / 14.59530, 1e-4);

	[Test]
	public void Dcg_matches_the_hand_computed_value() => RankingMetrics.Dcg(Ranking, 6).Should().BeApproximately(13.84826, 1e-4);

	[Test]
	public void Ndcg_cut_off_only_counts_the_first_k()
	{
		// DCG@3 = 7 + 1.89279 + 3.5 = 12.39279; ideal@3 = 7 + 4.41641 + 1.5 = 12.91641
		RankingMetrics.Ndcg(Ranking, Pool, 3).Should().BeApproximately(12.39279 / 12.91641, 1e-4);
	}

	[Test]
	public void Ndcg_counts_judged_documents_the_engine_did_not_return_in_the_ideal()
	{
		// the engine returned one grade-1 document; a grade-3 one exists and was missed
		RankingMetrics.Ndcg([1], [1, 3], 1).Should().BeApproximately(1.0 / 7.0, 1e-9);
	}

	[Test]
	public void Ndcg_is_undefined_without_a_relevant_document() => RankingMetrics.Ndcg([null, 0], [0], 5).Should().BeNull();

	[Test]
	public void Unjudged_documents_gain_nothing() => RankingMetrics.Dcg([null, null, 3], 3).Should().BeApproximately(7 / 2.0, 1e-9);

	[Test]
	public void Success_looks_only_at_the_first_k()
	{
		int?[] ranking = [0, 0, 2];
		RankingMetrics.Success(ranking, 2).Should().Be(0);
		RankingMetrics.Success(ranking, 3).Should().Be(1);
	}

	[Test]
	public void The_threshold_decides_what_counts_as_relevant()
	{
		int?[] ranking = [1, 2];
		RankingMetrics.Success(ranking, 1, threshold: 2).Should().Be(0);
		RankingMetrics.ReciprocalRank(ranking, 2, threshold: 2).Should().Be(0.5);
	}

	[Test]
	public void Reciprocal_rank_is_one_over_the_first_relevant_rank()
	{
		RankingMetrics.ReciprocalRank([0, null, 2, 3], 10).Should().BeApproximately(1.0 / 3, 1e-12);
		RankingMetrics.ReciprocalRank([0, null, 2, 3], 2).Should().Be(0);
	}

	[Test]
	public void Precision_divides_by_k_even_when_fewer_results_come_back() => RankingMetrics.Precision([1, 1], 4).Should().Be(0.5);

	[Test]
	public void Recall_divides_by_every_relevant_document_in_the_pool()
	{
		RankingMetrics.Recall([3, 0, 1], [3, 2, 1, 0], 3).Should().BeApproximately(2.0 / 3, 1e-12);
		RankingMetrics.Recall([3], [0], 3).Should().BeNull();
	}

	[Test]
	public void Err_for_a_single_perfect_document_is_its_stopping_probability() => RankingMetrics.Err([3], [3], 1).Should().BeApproximately(7.0 / 8, 1e-12);

	[Test]
	public void Err_discounts_by_the_chance_the_user_already_stopped()
	{
		// R1 = (2^1 - 1) / 8 = 0.125, R2 = 7/8: 0.125 + (1 - 0.125) * 0.875 / 2
		RankingMetrics.Err([1, 3], [1, 3], 2).Should().BeApproximately(0.125 + (0.875 * 0.875 / 2), 1e-12);
	}

	[Test]
	public void Judged_is_the_share_of_the_top_k_with_a_judgement() => RankingMetrics.Judged([3, null, 0, null], 4).Should().Be(0.5);

	[Test]
	public void Metric_specs_parse_and_print_the_same_name()
	{
		MetricSpec.Parse("NDCG@10").Name.Should().Be("ndcg@10");
		MetricSpec.Parse("success@3").Should().Be(new MetricSpec(MetricKind.Success, 3));
		MetricSpec.Parse("p@5").Kind.Should().Be(MetricKind.Precision);
	}

	[Test]
	[Arguments("ndcg")]
	[Arguments("ndcg@0")]
	[Arguments("ndcg@x")]
	[Arguments("bogus@3")]
	[Arguments("@3")]
	public void Bad_metric_specs_say_how_to_write_them(string text) =>
		new Action(() => MetricSpec.Parse(text)).Should().Throw<FormatException>().WithMessage("*kind@k*");

	[Test]
	public void Every_metric_stays_between_zero_and_one()
	{
		var grades = Gen.Int[-1, 3].List[0, 20];
		var missed = Gen.Int[0, 3].List[0, 10];
		Gen.Select(grades, missed, Gen.Int[1, 15]).Sample((ranking, missed, k) =>
		{
			// the pool holds every grade in the ranking, plus judged documents the engine did not return
			var pool = ranking.Where(g => g >= 0).Concat(missed).ToList();
			foreach (var kind in Enum.GetValues<MetricKind>())
			{
				var value = RankingMetrics.Compute(new MetricSpec(kind, k), ranking.Select(g => g < 0 ? (int?)null : g).ToList(), pool);
				if (value is { } v && (v < -1e-12 || v > 1 + 1e-12))
					throw new Exception($"{kind}@{k} = {v}");
			}
		});
	}

	[Test]
	public void The_ideal_ranking_scores_one()
	{
		Gen
			.Int[0, 3]
			.List[1, 20]
			.Sample(pool =>
			{
				var ideal = pool.OrderByDescending(g => g).Select(g => (int?)g).ToList();
				if (!pool.Any(g => g > 0))
					return;
				var ndcg = RankingMetrics.Ndcg(ideal, pool, 20)!.Value;
				if (Math.Abs(ndcg - 1) > 1e-9)
					throw new Exception($"nDCG of the ideal ranking was {ndcg}");
			});
	}

	[Test]
	public void Swapping_a_better_document_upwards_never_lowers_dcg()
	{
		Gen
			.Int[0, 3]
			.List[2, 12]
			.Sample(grades =>
			{
				var ranking = grades.Select(g => (int?)g).ToList();
				var sorted = grades.OrderByDescending(g => g).Select(g => (int?)g).ToList();
				if (RankingMetrics.Dcg(sorted, 20) + 1e-9 < RankingMetrics.Dcg(ranking, 20))
					throw new Exception("sorting by grade lowered DCG");
			});
	}

	[Test]
	public void Recall_and_success_never_fall_as_k_grows()
	{
		Gen.Select(Gen.Int[0, 3].List[1, 15], Gen.Int[0, 3].List[0, 10]).Sample((ranking, missed) =>
		{
			var pool = ranking.Concat(missed).ToList();
			var r = ranking.Select(g => (int?)g).ToList();
			double? previousRecall = 0;
			double previousSuccess = 0;
			for (var k = 1; k <= 15; k++)
			{
				var recall = RankingMetrics.Recall(r, pool, k);
				if (recall is { } now && now + 1e-12 < previousRecall)
					throw new Exception($"recall fell at k={k}");
				previousRecall = recall ?? previousRecall;
				var success = RankingMetrics.Success(r, k);
				if (success < previousSuccess)
					throw new Exception($"success fell at k={k}");
				previousSuccess = success;
			}
		});
	}
}
