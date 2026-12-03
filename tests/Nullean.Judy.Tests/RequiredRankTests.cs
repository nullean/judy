using System.Text.Json.Nodes;
using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Cli;
using Nullean.Judy.Import;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Reporting;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Tests;

public class RequiredRankTests
{
	// a hits at rank 1, b at rank 3, c never, d fails. The set default is 2; b overrides to 3, d to 1, and e has no check
	private const string Set =
		"""
		name: r
		k: 5
		required_rank: 2
		queries:
		  - {q: a, id: a, ratings: {/a: 3}}
		  - {q: b, id: b, required_rank: 3, ratings: {/b: 3}}
		  - {q: c, id: c, ratings: {/c: 3}}
		  - {q: d, id: d, required_rank: 1, ratings: {/d: 3}}
		""";

	private static readonly Dictionary<string, string[]> Results = new() { ["a"] = ["/a", "/x"], ["b"] = ["/x", "/y", "/b"], ["c"] = ["/x", "/y"], };

	private static async Task<(JudgementSet Set, Scorecard Card, ResultsData Data)> RunAsync(
		string yaml = Set,
		Dictionary<string, string[]>? results = null,
		JudgeCache? llm = null,
		bool includeLlm = false
	)
	{
		var set = JudgementSet.Parse(yaml);
		var hits = results ?? Results;
		var target = new DelegateTarget(
			"t",
			(r, _) => hits.TryGetValue(r.QueryId ?? "", out var ids)
				? Task.FromResult(new SearchOutcome([.. ids.Select(i => new Hit(i, null, null, null))], null))
				: throw new InvalidOperationException("boom")
		);
		var run = await SetRunner.RunAsync(set, target, IdNormalizer.None, new RunOptions { Attempts = 1 }, CancellationToken.None);
		var card = Scorecard.Compute(set, run, LabelBook.Create(set, IdNormalizer.None, llm, includeLlm));
		return (set, card, ResultsData.From(run, card, "human"));
	}

	[Test]
	public async Task A_query_misses_when_its_first_relevant_result_is_beyond_the_rank_or_absent()
	{
		var (_, card, _) = await RunAsync();

		var result = card.EvaluateRequiredRanks();

		// a: rank 1 <= 2 passes; b: rank 3 <= 3 passes (override); c: not found; d: error
		result.Checked.Should().Be(3);
		result.Errors.Should().Be(1);
		result.Misses.Should().Equal(new RankMiss("c", "c", 2, null));
		result.Passed.Should().BeFalse();
	}

	[Test]
	public async Task A_first_relevant_result_exactly_at_the_required_rank_passes_and_one_beyond_it_misses()
	{
		var (_, _, data) = await RunAsync(results: new() { ["a"] = ["/x", "/a"], ["b"] = ["/x", "/y", "/z", "/b"], ["c"] = ["/c"], ["d"] = ["/d"] });

		var result = RequiredRankResult.Evaluate(data.Items);

		result.Misses.Select(m => (m.Id, m.FoundRank)).Should().Equal(("b", 4));
	}

	[Test]
	public async Task A_query_whose_search_failed_is_an_error_and_not_a_miss()
	{
		var (_, _, data) = await RunAsync();

		var result = RequiredRankResult.Evaluate(data.Items);

		result.Misses.Should().NotContain(m => m.Id == "d");
		result.Errors.Should().Be(1);
		data.Errors.Should().Be(1);
	}

	[Test]
	public async Task The_query_value_overrides_the_set_default_and_a_set_without_either_checks_nothing()
	{
		var (_, card, _) = await RunAsync();
		card.Queries.Select(q => q.RequiredRank).Should().Equal(2, 3, 2, 1);

		var (_, none, _) = await RunAsync("name: r\nqueries:\n  - {q: a, id: a, ratings: {/a: 3}}\n", new() { ["a"] = ["/x"] });

		none.EvaluateRequiredRanks().Should().BeEquivalentTo(new RequiredRankResult(0, [], 0));
	}

	[Test]
	public async Task Human_labels_alone_do_not_count_an_unreviewed_llm_label_as_the_first_relevant_result()
	{
		const string yaml = "name: r\nk: 5\nrequired_rank: 1\nqueries:\n  - {q: a, id: a, ratings: {/other: 3}}\n";
		var llm = new JudgeCache([new LlmLabel("a", "/a", 3, "m", "p", "k", null, null, null)]);
		var results = new Dictionary<string, string[]> { ["a"] = ["/a", "/other"] };

		var (_, all, _) = await RunAsync(yaml, results, llm, includeLlm: true);
		var (_, human, _) = await RunAsync(yaml, results, llm, includeLlm: false);

		all.EvaluateRequiredRanks().Passed.Should().BeTrue();
		var misses = human.EvaluateRequiredRanks().Misses;
		misses.Should().ContainSingle().Which.FoundRank.Should().Be(2);
	}

	[Test]
	public void The_set_and_the_query_round_trip_through_yaml()
	{
		var set = JudgementSet.Parse(Set);

		var back = JudgementSet.Parse(set.ToYaml());

		back.RequiredRank.Should().Be(2);
		back.Queries.Select(q => q.RequiredRank).Should().Equal(null, 3, null, 1);
	}

	[Test]
	[Arguments("required_rank: 0\n", "required_rank (line 2) must be 1 or more")]
	[Arguments("required_rank: -3\n", "required_rank (line 2) must be 1 or more")]
	[Arguments("required_rank: 2.5\n", "required_rank (line 2)")]
	[Arguments("required_rank: soon\n", "required_rank (line 2)")]
	public void A_set_level_required_rank_must_be_a_positive_whole_number(string line, string message) =>
		new Action(() => JudgementSet.Parse("name: x\n" + line + "queries:\n  - {q: a, ratings: {/a: 3}}\n"))
			.Should()
			.Throw<FormatException>()
			.WithMessage($"*{message}*");

	[Test]
	[Arguments("0", "must be 1 or more")]
	[Arguments("-1", "must be 1 or more")]
	[Arguments("1.5", "line 3")]
	public void A_query_level_required_rank_must_be_a_positive_whole_number_and_the_error_names_the_line(string value, string message) =>
		new Action(() => JudgementSet.Parse($"name: x\nqueries:\n  - {{q: a, required_rank: {value}, ratings: {{/a: 3}}}}\n"))
			.Should()
			.Throw<FormatException>()
			.WithMessage($"*required_rank of query 'a'*{message}*");

	[Test]
	public async Task The_results_file_records_the_required_rank_per_item_and_reads_files_without_it()
	{
		var (_, _, data) = await RunAsync();

		var back = ResultsData.Parse(data.ToYaml());

		back.Items.Select(i => i.RequiredRank).Should().Equal(2, 3, 2, 1);
		var old = ResultsData.Parse(
			"set: s\ntarget: t\nk: 5\nlabels: human\nqueries: 1\nscorable: 1\nerrors: 0\nscorecard: {ndcg@5: 1}\nresults:\n  - id: a\n    first: 1\n    metrics: {ndcg@5: 1}\n    hits: [\"3 /a\"]\n"
		);
		old.Items.Should().ContainSingle().Which.RequiredRank.Should().BeNull();
	}

	[Test]
	public async Task The_text_report_lists_each_miss_and_the_summary_line()
	{
		var (_, _, data) = await RunAsync();

		var text = ReportWriter.Text(data, [], []);

		text.Should().Contain("required ranks: 1 of 3 queries missed (1 not checked: the search failed)");
		text.Should().Contain("MISS c: needs rank 2, not found");
	}

	[Test]
	public async Task The_text_report_says_where_a_late_query_was_found()
	{
		var (_, _, data) = await RunAsync(results: new() { ["a"] = ["/x", "/y", "/a"], ["b"] = ["/b"], ["c"] = ["/c"], ["d"] = ["/d"] });

		ReportWriter.Text(data, [], []).Should().Contain("required ranks: 1 of 4 queries missed").And.Contain("MISS a: needs rank 2, found at rank 3");
	}

	[Test]
	public async Task The_markdown_report_has_a_table_of_misses()
	{
		var (_, _, data) = await RunAsync();

		var md = ReportWriter.Markdown(data, [], []);

		md.Should().Contain("required ranks: **1 of 3 queries missed**").And.Contain("| c | 2 | not found |");
	}

	[Test]
	public async Task A_report_without_required_ranks_prints_no_required_rank_section()
	{
		var (_, _, data) = await RunAsync("name: r\nqueries:\n  - {q: a, id: a, ratings: {/a: 3}}\n", new() { ["a"] = ["/a"] });

		ReportWriter.Text(data, [], []).Should().NotContain("required ranks");
		ReportWriter.Markdown(data, [], []).Should().NotContain("required ranks");
	}

	[Test]
	public void A_query_misses_exactly_when_its_first_relevant_rank_is_absent_or_beyond_the_required_rank()
	{
		Gen.Select(Gen.Int[1, 12], Gen.Int[0, 12].Select(n => n == 0 ? (int?)null : n), Gen.Bool).Sample((required, found, failed) =>
		{
			var item = new ResultItem("q", "q", null, failed ? "boom" : null, found, new Dictionary<string, double>(), [], RequiredRank: required);

			var result = RequiredRankResult.Evaluate([item]);

			var expected = !failed && (found is null || found > required);
			if (result.Misses.Count != (expected ? 1 : 0) || result.Checked != (failed ? 0 : 1) || result.Errors != (failed ? 1 : 0))
				throw new InvalidOperationException($"required {required}, found {found}, failed {failed}");
		});
	}

	[Test]
	public void The_website_search_importer_maps_required_rank_to_the_field_and_adds_no_rank_tag()
	{
		var csv = "query,expected_path,alternate_paths,source,mode,required_rank\nlogin,/login,,gsc,search,3\nhome,/,,gsc,typeahead,\n";

		var set = Importers.FromWebsiteSearch(csv, "ws");

		set.Queries.Select(q => q.RequiredRank).Should().Equal(3, null);
		set.Queries.SelectMany(q => q.Tags).Should().NotContain(t => t.StartsWith("rank:", StringComparison.Ordinal));
		JudgementSet.Parse(set.ToYaml()).Queries[0].RequiredRank.Should().Be(3);
	}

	[Test]
	[Arguments("0")]
	[Arguments("-2")]
	[Arguments("two")]
	public void The_website_search_importer_rejects_a_required_rank_that_is_not_a_positive_whole_number(string value) =>
		new Action(() => Importers.FromWebsiteSearch($"query,expected_path,required_rank\nlogin,/login,{value}\n", "ws"))
			.Should()
			.Throw<FormatException>()
			.WithMessage("*required_rank*login*");

	private const string CliSet =
		"name: fruit\nk: 5\nrequired_rank: 1\nqueries:\n  - {q: yellow fruit, id: q1, ratings: {/banana: 3, /lemon: 2}}\n  - {q: citrus, id: q3, ratings: {/lemon: 3}}\n";

	private static string Scratch(string run)
	{
		var dir = Directory.CreateTempSubdirectory("judy-rr-").FullName;
		File.WriteAllText(Path.Combine(dir, "fruit.judgements.yaml"), CliSet);
		File.WriteAllText(Path.Combine(dir, "t.run"), run);
		File.WriteAllText(Path.Combine(dir, "judy.yaml"), "targets:\n  t: {run: {file: t.run}}\n");
		return dir;
	}

	[Test]
	public async Task Run_exits_1_and_lists_the_misses_in_json_when_a_query_misses_its_required_rank()
	{
		var dir = Scratch("q1 Q0 /apple 1 9 t\nq1 Q0 /banana 2 8 t\nq3 Q0 /lemon 1 9 t\n");
		var output = new StringWriter();
		try
		{
			var code = await new JudyCli(output, new StringWriter(), dir, _ => null).RunAsync(
				"fruit.judgements.yaml",
				"t",
				null,
				null,
				"json",
				"all",
				null,
				1,
				CancellationToken.None
			);

			code.Should().Be(ExitCode.Failed);
			var json = JsonNode.Parse(output.ToString())!["required_ranks"]!;
			json["checked"]!.GetValue<int>().Should().Be(2);
			json["missed"]!.GetValue<int>().Should().Be(1);
			json["misses"]![0]!["id"]!.GetValue<string>().Should().Be("q1");
			json["misses"]![0]!["required_rank"]!.GetValue<int>().Should().Be(1);
			json["misses"]![0]!["found_rank"]!.GetValue<int>().Should().Be(2);
			File.ReadAllText(Path.Combine(dir, "fruit.t.results.yaml")).Should().Contain("required_rank: 1");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public async Task Run_exits_0_when_every_query_meets_its_required_rank_and_prints_the_summary_line()
	{
		var dir = Scratch("q1 Q0 /banana 1 9 t\nq3 Q0 /lemon 1 9 t\n");
		var output = new StringWriter();
		try
		{
			var code = await new JudyCli(output, new StringWriter(), dir, _ => null).RunAsync(
				"fruit.judgements.yaml",
				"t",
				null,
				null,
				"text",
				"all",
				null,
				1,
				CancellationToken.None
			);

			code.Should().Be(ExitCode.Ok);
			output.ToString().Should().Contain("required ranks: 0 of 2 queries missed");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public void A_required_rank_beyond_k_is_rejected_at_the_set_level_with_the_line_value_and_k() =>
		new Action(() => JudgementSet.Parse("name: x\nk: 2\nrequired_rank: 5\nqueries:\n  - {q: a, ratings: {/a: 3}}\n"))
			.Should()
			.Throw<FormatException>()
			.WithMessage("*required_rank (line 3) is 5 but k is 2*");

	[Test]
	public void A_required_rank_beyond_k_is_rejected_at_the_query_level_with_the_line_value_and_k() =>
		new Action(() => JudgementSet.Parse("name: x\nk: 2\nqueries:\n  - {q: a, id: q1, required_rank: 5, ratings: {/a: 3}}\n"))
			.Should()
			.Throw<FormatException>()
			.WithMessage("*required_rank of query 'q1' (line 4) is 5 but k is 2*");

	[Test]
	public void A_required_rank_equal_to_k_is_accepted() =>
		JudgementSet.Parse("name: x\nk: 2\nrequired_rank: 2\nqueries:\n  - {q: a, ratings: {/a: 3}}\n").RequiredRank.Should().Be(2);

	[Test]
	public async Task A_k_override_below_a_required_rank_exits_2_before_any_search_is_sent()
	{
		var dir = Scratch("q1 Q0 /banana 1 9 t\nq3 Q0 /lemon 1 9 t\n");
		File.WriteAllText(
			Path.Combine(dir, "fruit.judgements.yaml"),
			"name: fruit\nk: 5\nqueries:\n  - {q: yellow fruit, id: q1, required_rank: 4, ratings: {/banana: 3}}\n"
		);
		var searches = 0;
		var err = new StringWriter();
		try
		{
			var cli = new JudyCli(new StringWriter(), err, dir, _ => null, (_, _) => new DelegateTarget("t", (_, _) =>
			{
				searches++;
				return Task.FromResult(new SearchOutcome([], null));
			}));

			var code = await cli.RunAsync("fruit.judgements.yaml", "t", null, null, "text", "all", 2, 1, CancellationToken.None);

			code.Should().Be(ExitCode.Usage);
			searches.Should().Be(0);
			err.ToString().Should().Contain("q1").And.Contain("k = 2");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public void The_importer_raises_k_to_the_largest_required_rank_and_keeps_ten_otherwise()
	{
		var high = Importers.FromWebsiteSearch("query,expected_path,required_rank\na,/a,25\nb,/b,3\n", "ws");
		var low = Importers.FromWebsiteSearch("query,expected_path,required_rank\na,/a,3\n", "ws");
		var none = Importers.FromWebsiteSearch("query,expected_path\na,/a\n", "ws");

		high.K.Should().Be(25);
		high.RequiredRankBeyond(high.K).Should().BeNull();
		low.K.Should().Be(10);
		none.K.Should().Be(10);
	}

	[Test]
	public async Task A_required_rank_above_k_in_a_set_built_in_code_is_not_a_false_miss_when_the_run_uses_a_deep_enough_k()
	{
		var set = new JudgementSet { Name = "r", K = 5, Queries = [new JudgedQuery { Id = "q1", Q = "q1", RequiredRank = 4, Ratings = [new("/banana", 3)] }] };
		var run = await SetRunner.RunAsync(
			set,
			new DelegateTarget(
				"t",
				(_, _) => Task.FromResult(new SearchOutcome([.. new[] { "/x", "/y", "/banana" }.Select(i => new Hit(i, null, null, null))], null))
			),
			IdNormalizer.None,
			new RunOptions(),
			CancellationToken.None
		);

		Scorecard.Compute(set, run, LabelBook.Create(set, IdNormalizer.None, null, false)).EvaluateRequiredRanks().Passed.Should().BeTrue();
	}

	[Test]
	public async Task A_query_with_nothing_judged_relevant_is_counted_as_unjudged_and_is_never_a_miss()
	{
		var (_, card, data) = await RunAsync(
			"name: r\nk: 5\nrequired_rank: 2\nqueries:\n  - {q: nothing judged, id: n, ratings: {}}\n  - {q: ok, id: a, ratings: {/a: 3}}\n",
			new() { ["n"] = ["/x"], ["a"] = ["/a"] }
		);

		var result = RequiredRankResult.Evaluate(data.Items);

		result.Unjudged.Should().Be(1);
		result.Checked.Should().Be(1);
		result.Misses.Should().BeEmpty();
		ReportWriter.Text(data, [], []).Should().Contain("required ranks: 0 of 1 queries missed (1 not checked: nothing is judged relevant)");
		ReportWriter.Markdown(data, [], []).Should().Contain("(1 not checked: nothing is judged relevant)");
		ResultsData.Parse(data.ToYaml()).Items.Select(i => i.Unjudged).Should().Equal(true, false);
		card.EvaluateRequiredRanks().Unjudged.Should().Be(1);
	}

	[Test]
	public async Task Evaluating_the_scorecard_and_evaluating_its_results_items_agree()
	{
		var (_, card, data) = await RunAsync(
			"name: r\nk: 5\nrequired_rank: 2\nqueries:\n  - {q: pass, id: p, ratings: {/p: 3}}\n  - {q: miss, id: m, ratings: {/m: 3}}\n  - {q: gone, id: g, ratings: {/g: 3}}\n  - {q: none, id: n, ratings: {}}\n  - {q: err, id: e, ratings: {/e: 3}}\n  - {q: free, id: f, required_rank: 5, ratings: {/f: 3}}\n",
			new() { ["p"] = ["/p"], ["m"] = ["/x", "/y", "/m"], ["g"] = ["/x"], ["n"] = ["/x"], ["f"] = ["/x", "/f"] }
		);

		var fromCard = card.EvaluateRequiredRanks();
		var fromData = RequiredRankResult.Evaluate(data.Items);

		fromCard.Should().BeEquivalentTo(fromData);
		fromData.Checked.Should().Be(4);
		fromData.Misses.Select(m => m.Id).Should().Equal("m", "g");
		fromData.Errors.Should().Be(1);
		fromData.Unjudged.Should().Be(1);
	}

	[Test]
	[Arguments("0")]
	[Arguments("-4")]
	public void A_results_file_with_a_required_rank_below_one_is_rejected(string value) =>
		new Action(
			() => ResultsData.Parse(
				"set: s\ntarget: t\nk: 5\nlabels: human\nqueries: 1\nscorable: 1\nerrors: 0\nscorecard: {ndcg@5: 1}\nresults:\n  - id: a\n    required_rank: " +
					value + "\n    metrics: {}\n    hits: []\n"
			)
		).Should().Throw<FormatException>().WithMessage("*required_rank*must be 1 or more*");
}
