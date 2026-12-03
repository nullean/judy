using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Metrics;
using Nullean.Judy.Model;

namespace Nullean.Judy.Tests;

public class ThresholdRoundTripTests
{
	private static string Yaml(string threshold) => "name: t\nk: 5\n" + threshold + "queries:\n  - {q: a, id: a, ratings: {/a: 3}}\n";

	[Test]
	public void A_non_default_threshold_survives_a_round_trip()
	{
		var set = JudgementSet.Parse(Yaml("threshold: 2\n"));
		set.Threshold.Should().Be(2);

		var written = set.ToYaml();

		written.Should().Contain("threshold: 2");
		JudgementSet.Parse(written).Threshold.Should().Be(2);
	}

	[Test]
	public void The_default_threshold_is_not_written()
	{
		var written = JudgementSet.Parse(Yaml("")).ToYaml();

		written.Should().NotContain("threshold");
		JudgementSet.Parse(written).Threshold.Should().Be(RankingMetrics.DefaultThreshold);
	}

	[Test]
	public void Any_threshold_round_trips()
	{
		Gen.Int[0, 3].Sample(threshold =>
		{
			var set = JudgementSet.Parse(Yaml($"threshold: {threshold}\n"));
			JudgementSet.Parse(set.ToYaml()).Threshold.Should().Be(threshold);
		});
	}
}
