using AwesomeAssertions;
using Nullean.Judy.Comparing;
using Nullean.Judy.Metrics;
using Nullean.Judy.Model;
using Nullean.Judy.Modes;
using Nullean.Judy.Reporting;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Tests;

public class PlainWordsTests
{
	private static ResultsData Data(
		string target,
		double[] scores,
		Dictionary<string, double>? card = null,
		IReadOnlyList<KeyValuePair<string, IReadOnlyDictionary<string, double>>>? tags = null
	) =>
		new()
		{
			Set = "s",
			Target = target,
			K = 10,
			Labels = "human",
			Queries = scores.Length,
			Scorable = scores.Length,
			Errors = 0,
			Scorecard = card ?? new Dictionary<string, double> { ["ndcg@10"] = scores.Average() },
			ByTag = tags ?? [],
			Items = [.. scores.Select((s, i) => new ResultItem("q" + i, "query " + i, null, null, 1, new Dictionary<string, double> { ["ndcg@10"] = s }, []))],
		};

	[Test]
	public void A_clear_win_says_better_and_unlikely_to_be_chance()
	{
		var baseline = Data("old", [.. Enumerable.Repeat(0.4, 20)]);
		var candidate = Data("new", [.. Enumerable.Repeat(0.9, 14), .. Enumerable.Repeat(0.1, 4), .. Enumerable.Repeat(0.4, 2)]);

		var lines = PlainWords.Comparison(Comparison.Compute(baseline, candidate, "ndcg@10"));

		lines[0].Should().Contain("new is better than old").And.Contain("unlikely to be chance").And.Contain("goes up by");
		lines[1].Should().Contain("14 of 20 queries improved (70%)").And.Contain("4 got worse (20%)").And.Contain("2 did not change");
		lines.Should().Contain(
			l => l.Contains("Read 'most regressed'", StringComparison.Ordinal),
			"a better mean with 20% of queries worse deserves a warning"
		);
	}

	[Test]
	public void A_loss_says_worse_and_a_wash_with_few_queries_says_there_is_no_verdict()
	{
		var baseline = Data("old", [.. Enumerable.Repeat(0.9, 20)]);
		var worse = PlainWords.Comparison(Comparison.Compute(baseline, Data("new", [.. Enumerable.Repeat(0.3, 20)]), "ndcg@10"));
		var wash = PlainWords.Comparison(Comparison.Compute(Data("a", [0.5, 0.6, 0.4]), Data("b", [0.6, 0.5, 0.4]), "ndcg@10"));

		worse[0].Should().Contain("new is worse than old").And.Contain("goes down by");
		wash[0].Should().Contain("No reliable difference").And.Contain("only 3 queries");
	}

	[Test]
	public void A_scorecard_explains_each_number_and_flags_poor_judgement_coverage()
	{
		var card = new Dictionary<string, double>
		{
			["success@1"] = 0.8,
			["success@3"] = 0.9,
			["ndcg@10"] = 0.6,
			["mrr@10"] = 0.5,
			["recall@10"] = 0.05,
			["judged@10"] = 0.5,
		};
		var data = Data("t", [0.6, 0.6], card);
		ResultItem[] misses = [data.Items[0]];

		var lines = PlainWords.Scorecard(data, [], misses);

		lines.Should().Contain(
			l => l.Contains("For 80% of queries the first result is relevant", StringComparison.Ordinal) && l.Contains("90%", StringComparison.Ordinal)
		);
		lines.Should().Contain(l => l.StartsWith("ndcg@10 is 0.600: the top 10 earns 60%", StringComparison.Ordinal));
		lines.Should().Contain(l => l.Contains("roughly rank 2", StringComparison.Ordinal));
		lines.Should().Contain(
			l => l.Contains("recall@10 is 0.050", StringComparison.Ordinal) && l.Contains("low when many documents", StringComparison.Ordinal)
		);
		lines.Should().Contain(
			l => l.Contains("50% of the top 10 results have a judgement (poorly covered)", StringComparison.Ordinal) && l.Contains(
				"judy judge",
				StringComparison.Ordinal
			)
		);
		lines.Should().Contain(l => l.StartsWith("1 of 2 queries (50%) returned nothing relevant", StringComparison.Ordinal));
	}

	[Test]
	public void High_recall_and_good_coverage_get_no_warning()
	{
		var card = new Dictionary<string, double> { ["ndcg@10"] = 0.9, ["recall@10"] = 0.9, ["judged@10"] = 0.95 };

		var lines = PlainWords.Scorecard(Data("t", [0.9], card), [], []);

		lines.Should().Contain(l => l.Contains("(well covered)", StringComparison.Ordinal) && !l.Contains("judy judge", StringComparison.Ordinal));
		lines.Should().Contain(l => l.StartsWith("recall@10 is 0.900", StringComparison.Ordinal) && !l.Contains("low when", StringComparison.Ordinal));
	}

	[Test]
	public void The_weakest_group_and_failed_gates_are_named()
	{
		IReadOnlyList<KeyValuePair<string, IReadOnlyDictionary<string, double>>> tags =
		[
			new("words:1", new Dictionary<string, double> { ["ndcg@10"] = 0.9 }),
			new("words:3+", new Dictionary<string, double> { ["ndcg@10"] = 0.5 }),
		];
		var data = Data("t", [0.7], null, tags);
		var failed = new GateResult(new Gate("t", new MetricSpec(MetricKind.Ndcg, 10), 0.8), 0.7, false);

		var lines = PlainWords.Scorecard(data, [failed], []);

		lines.Should().Contain(
			l => l.Contains("By words, words:3+ scores lowest", StringComparison.Ordinal) && l.Contains("words:1 highest", StringComparison.Ordinal)
		);
		lines.Should().Contain(
			l => l.StartsWith("1 of 1 gate failed (ndcg@10)", StringComparison.Ordinal) && l.Contains("exit code 1", StringComparison.Ordinal)
		);
	}

	[Test]
	public void A_router_is_defined_and_judged_against_always_using_the_best_mode()
	{
		var lexical = Data("lex", [0.4, 0.4, 0.4, 0.4]);
		var semantic = Data("sem", [0.6, 0.6, 0.6, 0.6]);
		var worse = Data("router", [0.5, 0.5, 0.5, 0.5]);
		var better = Data("router", [0.7, 0.7, 0.7, 0.7]);

		var below = PlainWords.Modes(ModeAnalysis.Compute([lexical, semantic], worse, "ndcg@10"));
		var above = PlainWords.Modes(ModeAnalysis.Compute([lexical, semantic], better, "ndcg@10"));

		below[0].Should().Contain("sem is the best way to search here").And.Contain("A router is the logic that picks");
		below.Should().Contain(
			l => l.Contains("below always using sem", StringComparison.Ordinal) && l.Contains("routing does not pay off", StringComparison.Ordinal)
		);
		above.Should().Contain(l => l.Contains("above always using sem", StringComparison.Ordinal) && l.Contains("routing pays off", StringComparison.Ordinal));
	}

	[Test]
	public void A_router_that_only_ties_the_best_mode_does_not_pay_off()
	{
		var lines = PlainWords.Modes(ModeAnalysis.Compute([Data("lex", [0.4, 0.4]), Data("sem", [0.6, 0.6])], Data("router", [0.6, 0.6]), "ndcg@10"));

		lines.Should().Contain(
			l => l.Contains("the same as always using sem", StringComparison.Ordinal) && l.Contains("does not pay off", StringComparison.Ordinal)
		);
	}

	[Test]
	public void The_text_block_wraps_and_the_markdown_block_uses_bullets()
	{
		var lines = PlainWords.Comparison(
			Comparison.Compute(Data("a", [.. Enumerable.Repeat(0.4, 20)]), Data("b", [.. Enumerable.Repeat(0.9, 20)]), "ndcg@10")
		);

		var text = PlainWords.Text(lines);
		var markdown = PlainWords.Markdown(lines);

		text.Should().StartWith("\nin plain words\n");
		text.Split('\n').Should().OnlyContain(l => l.Length <= 100);
		markdown.Should().StartWith("\n**In plain words**\n\n- ");
		PlainWords.Text([]).Should().BeEmpty();
	}

	[Test]
	public async Task The_block_follows_the_numbers_unless_it_is_switched_off_and_json_never_has_it()
	{
		var dir = Directory.CreateTempSubdirectory("judy-plain-").FullName;
		try
		{
			File.WriteAllText(Path.Combine(dir, "a.yaml"), Data("old", [.. Enumerable.Repeat(0.4, 20)]).ToYaml());
			File.WriteAllText(Path.Combine(dir, "b.yaml"), Data("new", [.. Enumerable.Repeat(0.9, 20)]).ToYaml());

			async Task<string> Run(string format, bool explain)
			{
				var output = new StringWriter();
				var code = await new Cli.JudyCli(output, new StringWriter(), dir, _ => null).CompareAsync(
					null,
					"a.yaml",
					"b.yaml",
					null,
					null,
					"all",
					null,
					format,
					4,
					CancellationToken.None,
					explain
				);
				code.Should().Be(0);
				return output.ToString();
			}

			var withWords = await Run("text", true);
			var without = await Run("text", false);

			withWords.Should().StartWith(without, "the reading is added after today's output and changes none of it").And.Contain("\nin plain words\n");
			without.Should().NotContain("in plain words");
			(await Run("md", true)).Should().Contain("**In plain words**");
			(await Run("json", true)).Should().NotContain("plain words");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public void The_text_report_lists_a_change_that_rounds_to_zero_in_neither_most_list()
	{
		var baseline = Data("old", [0.5, 0.5, 0.5, 0.5]);
		var candidate = Data("new", [0.5002, 0.4998, 0.9, 0.1]);

		var text = ReportWriter.Text(Comparison.Compute(baseline, candidate, "ndcg@10"));

		text.Should().Contain("most improved").And.Contain("+0.400").And.Contain("most regressed").And.Contain("-0.400");
		text.Should().NotContain("query 0").And.NotContain("query 1");
	}
}
