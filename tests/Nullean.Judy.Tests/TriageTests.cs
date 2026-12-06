using AwesomeAssertions;
using Nullean.Judy.Advising;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Tests;

public class TriageTests
{
	private const string Yaml =
		"""
		name: t
		k: 4
		queries:
		  - {q: ok, id: ok, ratings: {/a: 3}}
		  - {q: low, id: low, ratings: {/a: 3, /x: 0}}
		  - {q: missing, id: missing, ratings: {/a: 3, /x: 0, /y: 0}}
		  - {q: unjudged, id: unj, ratings: {/a: 3}}
		  - {q: pending, id: pend, ratings: {/a: 3}}
		  - {q: gone, id: gone, ratings: {/gone: 3}}
		  - {q: boom, id: boom, ratings: {/a: 3}}
		  - {q: nothing known, id: none, ratings: {/x: 0}}
		""";

	private static readonly Dictionary<string, string[]> Results = new()
	{
		["ok"] = ["/a", "/x"],
		["low"] = ["/x", "/a"],
		["missing"] = ["/x", "/y"],
		["unj"] = ["/u", "/a"],
		["pend"] = ["/p", "/a"],
		["gone"] = ["/u"],
		["none"] = ["/x"],
	};

	private static async Task<(JudgementSet Set, Scorecard Card)> ScoreAsync(Dictionary<string, string[]>? results = null)
	{
		var set = JudgementSet.Parse(Yaml);
		var hits = results ?? Results;
		var target = new DelegateTarget(
			"t",
			(r, _) => hits.TryGetValue(r.QueryId ?? "", out var ids)
				? Task.FromResult(new SearchOutcome([.. ids.Select(i => new Hit(i, null, null, null))], null))
				: throw new InvalidOperationException("boom")
		);
		IReadOnlySet<string> present = new HashSet<string> { "/a", "/x", "/y", "/u", "/p" };
		var run = await SetRunner.RunAsync(
			set,
			target,
			IdNormalizer.None,
			new RunOptions { Attempts = 1, Presence = (_, _) => Task.FromResult(present) },
			CancellationToken.None
		);
		var llm = new JudgeCache([new LlmLabel("pend", "/p", 3, "m", "p", "k", "looks right", null, null)]);
		return (set, Scorecard.Compute(set, run, LabelBook.Create(set, IdNormalizer.None, llm, includeLlm: true)));
	}

	[Test]
	public async Task Every_miss_lands_in_exactly_one_bucket()
	{
		var (set, card) = await ScoreAsync();

		var result = Triage.Classify(card, set);

		result
			.Misses
			.ToDictionary(m => m.Id, m => m.Kind)
			.Should()
			.BeEquivalentTo(new Dictionary<string, MissKind>
			{
				["low"] = MissKind.RankedLow,
				["missing"] = MissKind.NotRetrieved,
				["unj"] = MissKind.UnjudgedAbove,
				["pend"] = MissKind.Pending,
				["gone"] = MissKind.Stale,
			});
	}

	[Test]
	public async Task A_query_answered_first_a_failed_search_and_a_query_with_nothing_relevant_are_not_misses()
	{
		var (set, card) = await ScoreAsync();

		var result = Triage.Classify(card, set);

		result.Misses.Select(m => m.Id).Should().NotContain(["ok", "boom", "none"]);
		result.Scorable.Should().Be(6);
		result.Answered.Should().Be(1);
		result.Errors.Should().Be(1);
	}

	[Test]
	public async Task A_stale_query_is_stale_even_when_unjudged_pages_rank_above()
	{
		var (set, card) = await ScoreAsync();

		Triage.Classify(card, set).Misses.Single(m => m.Id == "gone").Kind.Should().Be(MissKind.Stale);
	}

	[Test]
	public async Task A_pending_label_wins_over_unjudged_pages_because_reviewing_is_free()
	{
		var results = new Dictionary<string, string[]>(Results) { ["pend"] = ["/u", "/p", "/a"] };
		var (set, card) = await ScoreAsync(results);

		var miss = Triage.Classify(card, set).Misses.Single(m => m.Id == "pend");

		miss.Kind.Should().Be(MissKind.Pending);
		miss.Pending.Should().Be(1);
		miss.Unjudged.Should().Be(1);
		miss.FirstTrustedRank.Should().Be(3);
	}

	[Test]
	public async Task A_miss_reports_the_first_trusted_rank_and_how_many_unjudged_pages_outrank_it()
	{
		var results = new Dictionary<string, string[]>(Results) { ["unj"] = ["/u", "/u2", "/a"] };
		var (set, card) = await ScoreAsync(results);

		var miss = Triage.Classify(card, set).Misses.Single(m => m.Id == "unj");

		miss.FirstTrustedRank.Should().Be(3);
		miss.Unjudged.Should().Be(2);
		Triage.Classify(card, set).Misses.Single(m => m.Id == "missing").FirstTrustedRank.Should().BeNull();
	}

	[Test]
	public async Task The_unjudged_share_counts_returned_documents_nobody_rated()
	{
		var (set, card) = await ScoreAsync();

		var result = Triage.Classify(card, set);

		// returned: ok 2, low 2, missing 2, unj 2, pend 2, gone 1, none 1; unjudged: /x (ok), /u (unj), /u (gone)
		result.ReturnedHits.Should().Be(12);
		result.UnjudgedHits.Should().Be(3);
		result.UnjudgedShare.Should().BeApproximately(3.0 / 12, 1e-9);
	}

	private static TriageContext Context(string? config = null) => new("sets/t.judgements.yaml", "t", config, "sets/t.t.results.yaml", "t");

	[Test]
	public async Task The_text_names_every_bucket_and_the_commands_to_run_next()
	{
		var (set, card) = await ScoreAsync();

		var text = TriageReport.Text(Triage.Classify(card, set), Context("judy.yaml"));

		text
			.Should()
			.Contain("stale (1)")
			.And
			.Contain("pending review (1)")
			.And
			.Contain("unjudged above (1)")
			.And
			.Contain("not retrieved (1)")
			.And
			.Contain("ranked low (1)");
		text.Should().Contain("judy review sets/t.judgements.yaml");
		text.Should().Contain("judy judge sets/t.judgements.yaml --target t --config judy.yaml --dry-run");
		text.Should().Contain("judy diagnose sets/t.judgements.yaml --target t --config judy.yaml --query missing --query low --dry-run");
		text.Should().Contain("judy compare sets/t.t.results.yaml t --set sets/t.judgements.yaml --config judy.yaml");
	}

	[Test]
	public async Task The_commands_come_in_the_order_that_costs_least_first()
	{
		var (set, card) = await ScoreAsync();

		var commands = TriageReport.Next(Triage.Classify(card, set), Context()).Select(n => n.Command.Split(' ')[1]).ToList();

		commands.Should().StartWith(["review", "judge", "diagnose"]);
	}

	[Test]
	public async Task A_set_with_no_misses_says_there_is_nothing_to_fix()
	{
		var set = JudgementSet.Parse("name: t\nk: 2\nqueries:\n  - {q: a, id: a, ratings: {/a: 3}}\n");
		var target = new DelegateTarget("t", (_, _) => Task.FromResult(new SearchOutcome([new Hit("/a", null, null, null)], null)));
		var run = await SetRunner.RunAsync(set, target, IdNormalizer.None, new RunOptions(), CancellationToken.None);
		var card = Scorecard.Compute(set, run, LabelBook.Create(set, IdNormalizer.None, null, false));
		var result = Triage.Classify(card, set);

		TriageReport.Text(result, Context()).Should().Contain("nothing to fix");
		TriageReport.Next(result, Context()).Should().BeEmpty();
	}

	[Test]
	public async Task Many_unjudged_results_warn_that_a_miss_may_be_false_and_point_to_judge()
	{
		var results = Results.ToDictionary(r => r.Key, r => r.Value.Select(h => h == "/a" ? h : "/z" + h).ToArray());
		var (set, card) = await ScoreAsync(results);

		var result = Triage.Classify(card, set);

		result.UnjudgedShare.Should().BeGreaterThan(TriageReport.UnreliableShare);
		TriageReport.Text(result, Context()).Should().Contain("Judge before you tune");
	}

	[Test]
	public async Task The_json_carries_the_counts_each_miss_and_the_next_commands()
	{
		var (set, card) = await ScoreAsync();

		var json = TriageReport.Json(Triage.Classify(card, set), Context());

		json["counts"]!["ranked_low"]!.GetValue<int>().Should().Be(1);
		json["counts"]!["stale"]!.GetValue<int>().Should().Be(1);
		json["misses"]!.AsArray().Should().HaveCount(5);
		json["misses"]!.AsArray().Single(m => m!["id"]!.GetValue<string>() == "unj")!["unjudged_above"]!.GetValue<int>().Should().Be(1);
		json["next"]!.AsArray().Should().NotBeEmpty();
	}

	[Test]
	public async Task A_path_with_a_space_or_quote_is_quoted_so_the_command_can_be_pasted()
	{
		var (set, card) = await ScoreAsync();
		var context = Context() with { SetPath = "my sets/it's.judgements.yaml" };

		TriageReport.Text(Triage.Classify(card, set), context).Should().Contain("judy review 'my sets/it'\\''s.judgements.yaml'");
	}
}
