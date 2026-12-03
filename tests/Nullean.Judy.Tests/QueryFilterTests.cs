using System.Text.Json.Nodes;
using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Cli;
using Nullean.Judy.Comparing;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Tests;

public class QueryFilterTests
{
	// a: typeahead, words:1, rank 1; b: search, words:2, rank 2; c: search+hard, words:3+, no rank; d: typeahead, words:1, no rank
	private const string Set =
		"""
		name: mix
		description: a set that mixes surfaces
		k: 5
		required_rank: 2
		metrics: [ndcg@5]
		gates:
		  t: {ndcg@5: 1.1}
		docs: {ignored: true}
		queries:
		  - {q: banana, id: a, tags: [typeahead], required_rank: 1, ratings: {/a: 3}}
		  - {q: yellow fruit, id: b, tags: [search], ratings: {/b: 3}}
		  - {q: very red round fruit, id: c, tags: [search, hard], required_rank: 5, ratings: {/c: 3}}
		  - {q: kiwi, id: d, tags: [typeahead], ratings: {/d: 3}}
		""";

	private static JudgementSet Parsed() => JudgementSet.Parse(Set.Replace("docs: {ignored: true}\n", ""), "/x/mix.judgements.yaml");

	private static string[] Ids(JudgementSet set) => [.. set.Queries.Select(q => q.Id)];

	private static QueryFilter Filter(string[]? ids = null, string[]? tags = null, string[]? failed = null) =>
		new() { Ids = ids ?? [], Tags = tags ?? [], FailedIds = failed?.ToHashSet(StringComparer.Ordinal) };

	[Test]
	public void An_empty_filter_selects_every_query_and_says_so()
	{
		var filter = new QueryFilter();

		filter.IsEmpty.Should().BeTrue();
		Ids(filter.Apply(Parsed())).Should().Equal("a", "b", "c", "d");
	}

	[Test]
	public void Ids_select_any_of_the_named_queries_in_set_order()
	{
		Ids(Filter(ids: ["d", "b"]).Apply(Parsed())).Should().Equal("b", "d");
	}

	[Test]
	public void Every_positive_tag_must_be_present()
	{
		var set = Parsed();

		Ids(Filter(tags: ["search"]).Apply(set)).Should().Equal("b", "c");
		Ids(Filter(tags: ["search", "hard"]).Apply(set)).Should().Equal("c");
	}

	[Test]
	public void A_tag_with_a_bang_leaves_the_queries_that_have_it_out()
	{
		var set = Parsed();

		Ids(Filter(tags: ["!typeahead"]).Apply(set)).Should().Equal("b", "c");
		Ids(Filter(tags: ["search", "!hard"]).Apply(set)).Should().Equal("b");
	}

	[Test]
	public void The_words_groups_are_tags_a_filter_can_see()
	{
		var set = Parsed();

		Ids(Filter(tags: ["words:1"]).Apply(set)).Should().Equal("a", "d");
		Ids(Filter(tags: ["words:2"]).Apply(set)).Should().Equal("b");
		Ids(Filter(tags: ["words:3+"]).Apply(set)).Should().Equal("c");
	}

	[Test]
	[Arguments("mode:lexical")]
	[Arguments("mode:semantic")]
	[Arguments("!mode:hybrid")]
	public void A_mode_tag_is_rejected_because_it_depends_on_the_run(string tag) =>
		new Action(() => Filter(tags: [tag]).Apply(Parsed())).Should().Throw<FormatException>().WithMessage("*depends on the run*").WithMessage("*words:1*");

	[Test]
	public void The_failed_set_and_the_other_parts_combine_with_and()
	{
		var set = Parsed();

		Ids(Filter(failed: ["b", "c", "d"]).Apply(set)).Should().Equal("b", "c", "d");
		Ids(Filter(failed: ["b", "c", "d"], tags: ["search"]).Apply(set)).Should().Equal("b", "c");
		Ids(Filter(failed: ["b", "c", "d"], tags: ["search"], ids: ["c", "a"]).Apply(set)).Should().Equal("c");
		Ids(Filter(failed: ["zzz", "a"]).Apply(set)).Should().Equal("a");
	}

	[Test]
	public void An_unknown_id_is_an_error_that_names_it()
	{
		new Action(() => Filter(ids: ["a", "nope", "nada"]).Apply(Parsed())).Should().Throw<FormatException>().WithMessage("*not in the set: nope, nada*");
	}

	[Test]
	public void An_unknown_tag_is_an_error_that_names_it_and_lists_the_known_tags()
	{
		new Action(() => Filter(tags: ["serach", "!hard"]).Apply(Parsed()))
			.Should()
			.Throw<FormatException>()
			.WithMessage("*no query in the set has: serach*")
			.WithMessage("*hard*search*typeahead*words:1*");
	}

	[Test]
	public void A_combination_that_matches_nothing_is_an_error_and_not_an_empty_run()
	{
		new Action(() => Filter(tags: ["hard"], ids: ["a"]).Apply(Parsed())).Should().Throw<FormatException>().WithMessage("*No query in the set matches*");
	}

	[Test]
	public void A_subset_keeps_the_name_depth_metrics_gates_required_rank_and_source_path()
	{
		var set = Parsed();

		var subset = Filter(ids: ["b"]).Apply(set);

		subset.Name.Should().Be("mix");
		subset.Description.Should().Be("a set that mixes surfaces");
		subset.K.Should().Be(5);
		subset.RequiredRank.Should().Be(2);
		subset.Metrics.Select(m => m.Name).Should().Equal("ndcg@5");
		subset.Gates.Should().Equal(set.Gates);
		subset.SourcePath.Should().Be("/x/mix.judgements.yaml");
		subset.Threshold.Should().Be(set.Threshold);
		subset.MaxGrade.Should().Be(set.MaxGrade);
		subset.Queries.Should().ContainSingle().Which.Should().BeSameAs(set.Queries[1]);
		set.Queries.Should().HaveCount(4, "the original is not changed");
	}

	private static ResultItem Item(string id, int? first, int? required = null, string? error = null, bool unjudged = false, bool judged = true) =>
		new(
			id,
			id,
			null,
			error,
			first,
			judged ? new Dictionary<string, double> { ["ndcg@5"] = 0.5 } : new Dictionary<string, double>(),
			[],
			RequiredRank: required,
			Unjudged: unjudged
		);

	[Test]
	public void A_query_failed_when_it_errored_missed_its_required_rank_or_found_nothing_relevant()
	{
		ResultItem[] items =
		[
			Item("passes-at-rank", 2, 2),
			Item("passes-no-rank", 4),
			Item("late", 3, 2),
			Item("absent-with-rank", null, 5),
			Item("absent-no-rank", null),
			Item("errored", 1, 5, "boom"),
			Item("errored-no-rank", null, null, "boom"),
		];

		QueryFilter.FailedIn(items).Should().Equal("late", "absent-with-rank", "absent-no-rank", "errored", "errored-no-rank");
	}

	[Test]
	public void A_query_with_nothing_judged_relevant_is_not_failed_but_an_error_or_a_real_miss_still_is()
	{
		ResultItem[] items =
		[
			Item("unjudged-with-rank", null, 3, unjudged: true, judged: false),
			Item("unjudged-flag-alone", null, 3, unjudged: true),
			Item("nothing-judged-no-rank", null, judged: false),
			Item("errored-unjudged", null, 3, "boom", unjudged: true, judged: false),
			Item("real-miss", null, 3),
		];

		QueryFilter.FailedIn(items).Should().Equal("errored-unjudged", "real-miss");
	}

	[Test]
	public void The_failed_queries_are_read_from_a_results_file_written_by_hand()
	{
		const string yaml =
			"""
			set: mix
			target: t
			k: 5
			labels: human
			queries: 4
			scorable: 3
			errors: 1
			scorecard: {ndcg@5: 0.5}
			results:
			  - {id: a, first: 1, required_rank: 1, metrics: {ndcg@5: 1}, hits: ["3 /a"]}
			  - {id: b, first: 3, required_rank: 2, metrics: {ndcg@5: 0.5}, hits: []}
			  - {id: c, metrics: {ndcg@5: 0}, hits: []}
			  - {id: d, error: boom, metrics: {}, hits: []}
			""";

		QueryFilter.FailedIn(ResultsData.Parse(yaml).Items).Should().Equal("b", "c", "d");
	}

	[Test]
	public void A_partial_marker_round_trips_and_files_without_it_are_full_runs()
	{
		var data = ResultsData.Parse(
			"set: s\ntarget: t\nk: 5\nlabels: human\nqueries: 1\nscorable: 1\nerrors: 0\nfiltered: true\nscorecard: {ndcg@5: 1}\nresults: []\n"
		);

		data.Partial.Should().BeTrue();
		ResultsData.Parse(data.ToYaml()).Partial.Should().BeTrue();
		data.ToYaml().Should().Contain("filtered: true");
		var full = ResultsData.Parse("set: s\ntarget: t\nk: 5\nlabels: human\nqueries: 1\nscorable: 1\nerrors: 0\nscorecard: {ndcg@5: 1}\nresults: []\n");
		full.Partial.Should().BeFalse();
		full.ToYaml().Should().NotContain("filtered");
	}

	[Test]
	public void A_comparison_with_a_partial_side_says_so_and_a_full_one_does_not()
	{
		ResultsData Make(bool partial, params string[] ids) =>
			new()
			{
				Set = "s",
				Target = "t",
				K = 5,
				Labels = "human",
				Queries = ids.Length,
				Scorable = ids.Length,
				Errors = 0,
				Scorecard = new Dictionary<string, double> { ["ndcg@5"] = 1 },
				Partial = partial,
				Items = [.. ids.Select(i => new ResultItem(i, i, null, null, 1, new Dictionary<string, double> { ["ndcg@5"] = 1 }, []))],
			};

		var partial = Comparison.Compute(Make(false, "a", "b", "c"), Make(true, "b"), "ndcg@5");
		var full = Comparison.Compute(Make(false, "a", "b"), Make(false, "a", "b"), "ndcg@5");

		partial.PartialWarning.Should().Contain("the candidate (1 queries) is a partial run");
		partial.Paired.Should().Be(1);
		partial.Unpaired.Should().Be(2);
		full.PartialWarning.Should().BeNull();
		Reporting.ReportWriter.Text(partial).Should().Contain("NOTE: the candidate");
		Reporting.ReportWriter.Markdown(partial).Should().Contain("> **Note:** the candidate");
	}

	private static readonly Gen<JudgementSet> Sets = Gen.Select(Gen.Int[1, 8], Gen.Int[0, 3].List[8]).Select(
		(n, tagBits) => new JudgementSet
		{
			Name = "p",
			Queries =
			[
				.. Enumerable.Range(0, n).Select(
					i => new JudgedQuery
					{
						Id = "q" + i,
						Q = string.Join(' ', Enumerable.Repeat("w", 1 + i % 4)),
						Tags = [.. new[] { "t0", "t1" }.Where((_, bit) => (tagBits[i] >> bit & 1) == 1)],
					}
				),
			],
		}
	);

	[Test]
	public void Filtering_by_a_query_s_own_id_returns_exactly_that_query()
	{
		Sets.Sample(set =>
		{
			foreach (var query in set.Queries)
			{
				var result = Filter(ids: [query.Id]).Apply(set);
				if (result.Queries.Count != 1 || !ReferenceEquals(result.Queries[0], query))
					throw new InvalidOperationException($"id {query.Id} returned {string.Join(",", Ids(result))}");
			}
		});
	}

	[Test]
	public void A_positive_tag_filter_returns_a_subset_in_which_every_query_has_the_tag_and_a_negative_one_returns_the_rest()
	{
		Sets.Sample(set =>
		{
			foreach (var tag in new[] { "t0", "t1", "words:1", "words:2" })
			{
				if (!set.Queries.Any(q => QueryFilter.TagsOf(q).Contains(tag)))
					continue;
				var positive = Filter(tags: [tag]).Apply(set);
				if (!positive.Queries.All(q => set.Queries.Contains(q) && QueryFilter.TagsOf(q).Contains(tag)))
					throw new InvalidOperationException($"a query without {tag} was kept");
				var kept = set.Queries.Where(q => QueryFilter.TagsOf(q).Contains(tag)).Count();
				if (positive.Queries.Count != kept)
					throw new InvalidOperationException($"{tag} kept {positive.Queries.Count}, expected {kept}");
				if (set.Queries.Count == kept)
					continue;
				var negative = Filter(tags: ["!" + tag]).Apply(set);
				if (negative.Queries.Count + positive.Queries.Count != set.Queries.Count || negative.Queries.Any(q => QueryFilter.TagsOf(q).Contains(tag)))
					throw new InvalidOperationException($"!{tag} did not return the rest");
			}
		});
	}

	// ---- the commands ----

	private const string RunConfig = "targets:\n  t: {run: {file: unused.run}}\n";

	private sealed class Scratch : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-qf-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();
		public List<string> Searched { get; } = [];

		public Scratch()
		{
			File.WriteAllText(Path.Combine(Dir, "mix.judgements.yaml"), Set.Replace("docs: {ignored: true}\n", ""));
			File.WriteAllText(Path.Combine(Dir, "judy.yaml"), RunConfig);
		}

		// a ranks first, b third, c finds nothing, d fails; all of them report a request
		private ISearchTarget Target(Nullean.Judy.Configuration.JudyConfig c, Nullean.Judy.Configuration.TargetConfig t) =>
			new DelegateTarget("t", (r, _) =>
			{
				// a failing search is retried, so a repeat of the last id is the same query
				if (Searched.Count == 0 || Searched[^1] != r.QueryId)
					Searched.Add(r.QueryId ?? "");
				string[] hits = r.QueryId switch
				{
					"a" => ["/a", "/x"],
					"b" => ["/x", "/y", "/b"],
					"c" or "u" or "v" => ["/x"],
					"w" => ["/w"],
					_ => throw new InvalidOperationException("boom"),
				};
				return Task.FromResult(new SearchOutcome([.. hits.Select(i => new Hit(i, "T", "text", null))], "{\"query\":{\"match_all\":{}}}"));
			});

		public JudyCli Cli(LlmJudge? judge = null) => new(Out, Err, Dir, _ => null, Target, judge is null ? null : (_, _, _) => judge);

		public Task<int> Run(string[]? tags = null, string[]? query = null, string? failed = null, string format = "text", string? output = null) =>
			Cli().RunAsync("mix.judgements.yaml", "t", null, output, format, "all", null, 1, CancellationToken.None, false, tags, query, failed);

		public string Path_(string name) => Path.Combine(Dir, name);

		public string Read(string name) => File.ReadAllText(Path.Combine(Dir, name));

		public void Dispose() => Directory.Delete(Dir, true);
	}

	[Test]
	public async Task A_full_run_still_writes_the_results_file_and_the_gates_still_count()
	{
		using var s = new Scratch();

		var code = await s.Run();

		code.Should().Be(ExitCode.Io, "query d failed");
		File.Exists(s.Path_("mix.t.results.yaml")).Should().BeTrue();
		File.Exists(s.Path_("mix.t.partial.results.yaml")).Should().BeFalse();
		s.Read("mix.t.results.yaml").Should().NotContain("filtered");
		s.Searched.Should().BeEquivalentTo("a", "b", "c", "d");
	}

	[Test]
	public async Task A_filtered_run_writes_a_partial_file_and_leaves_the_full_one_and_its_requests_untouched()
	{
		using var s = new Scratch();
		await s.Run();
		var full = s.Read("mix.t.results.yaml");
		var requests = s.Read("mix.t.requests.jsonl");
		s.Searched.Clear();
		File.SetLastWriteTimeUtc(s.Path_("mix.t.results.yaml"), new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));

		var code = await s.Run(query: ["b"]);

		code.Should().Be(ExitCode.Failed, "b missed its required rank of 2");
		s.Searched.Should().Equal("b");
		s.Read("mix.t.results.yaml").Should().Be(full);
		s.Read("mix.t.requests.jsonl").Should().Be(requests);
		File.GetLastWriteTimeUtc(s.Path_("mix.t.results.yaml")).Year.Should().Be(2020);
		var partial = ResultsData.Parse(s.Read("mix.t.partial.results.yaml"));
		partial.Partial.Should().BeTrue();
		partial.Items.Select(i => i.Id).Should().Equal("b");
		File.Exists(s.Path_("mix.t.partial.requests.jsonl")).Should().BeTrue();
		s
			.Err
			.ToString()
			.Should()
			.Contain("wrote mix.t.partial.results.yaml")
			.And
			.Contain("full results file is untouched")
			.And
			.Contain("filtered: 1 of 4 queries");
	}

	private const string Unjudged =
		"""
		name: unj
		k: 5
		queries:
		  - {q: u, id: u, required_rank: 2, ratings: {}}
		  - {q: v, id: v, ratings: {}}
		  - {q: w, id: w, required_rank: 1, ratings: {/w: 3}}
		  - {q: e, id: e, required_rank: 2, ratings: {/e: 3}}
		""";

	[Test]
	public async Task Failed_does_not_select_a_query_with_nothing_judged_relevant_in_a_real_run()
	{
		using var s = new Scratch();
		File.WriteAllText(s.Path_("unj.judgements.yaml"), Unjudged);
		await s.Cli().RunAsync("unj.judgements.yaml", "t", null, null, "text", "all", null, 1, CancellationToken.None, false);
		s.Searched.Clear();

		await s.Cli().RunAsync("unj.judgements.yaml", "t", null, null, "text", "all", null, 1, CancellationToken.None, false, null, null, "unj.t.results.yaml");

		// u (required rank, nothing judged) and v (no rank, nothing judged) are not failures; e errored; w passed
		s.Searched.Should().Equal("e");
	}

	[Test]
	public async Task A_filtered_run_reports_an_unjudged_query_as_not_checked_and_json_stays_valid()
	{
		using var s = new Scratch();
		File.WriteAllText(s.Path_("unj.judgements.yaml"), Unjudged);

		var code = await s.Cli().RunAsync("unj.judgements.yaml", "t", null, null, "json", "all", null, 1, CancellationToken.None, false, null, ["u"], null);

		code.Should().Be(ExitCode.Ok);
		var json = JsonNode.Parse(s.Out.ToString())!["required_ranks"]!;
		json["unjudged"]!.GetValue<int>().Should().Be(1);
		json["missed"]!.GetValue<int>().Should().Be(0);
		s.Err.ToString().Should().Contain("filtered: 1 of 4 queries");
		s.Out.GetStringBuilder().Clear();

		await s.Cli().RunAsync("unj.judgements.yaml", "t", null, null, "text", "all", null, 1, CancellationToken.None, false, null, ["u"], null);

		s.Out.ToString().Should().Contain("not checked: nothing is judged relevant");
	}

	[Test]
	public async Task A_filtered_run_still_refuses_a_k_below_a_required_rank_of_the_selected_queries()
	{
		using var s = new Scratch();

		// c has required_rank 5; a (rank 1) fits in k = 3
		var tooSmall = await s.Cli().RunAsync("mix.judgements.yaml", "t", null, null, "text", "all", 3, 1, CancellationToken.None, false, null, ["c"], null);
		var searchedAfterRefusal = s.Searched.Count;
		var fits = await s.Cli().RunAsync("mix.judgements.yaml", "t", null, null, "text", "all", 3, 1, CancellationToken.None, false, null, ["a"], null);

		tooSmall.Should().Be(ExitCode.Usage);
		searchedAfterRefusal.Should().Be(0, "the guard runs before any search");
		s.Err.ToString().Should().Contain("'c'").And.Contain("k = 3");
		fits.Should().Be(ExitCode.Ok);
	}

	[Test]
	public void A_subset_keeps_the_required_ranks_so_the_k_guard_sees_them()
	{
		var subset = Filter(ids: ["c"]).Apply(Parsed());

		subset.RequiredRankBeyond(3).Should().Contain("'c'");
		subset.RequiredRankBeyond(5).Should().BeNull();
	}

	[Test]
	public async Task A_filtered_run_writes_its_partial_file_under_the_output_folder()
	{
		using var s = new Scratch();

		await s.Run(tags: ["search"], output: "out");

		File.Exists(s.Path_("out/mix.t.partial.results.yaml")).Should().BeTrue();
		File.Exists(s.Path_("mix.t.partial.results.yaml")).Should().BeFalse();
		File.Exists(s.Path_("mix.t.results.yaml")).Should().BeFalse();
	}

	[Test]
	public async Task A_filtered_run_checks_required_ranks_but_not_gates_and_says_so()
	{
		using var s = new Scratch();

		// a ranks first (rank 1 needed): the gate ndcg@5 >= 1.1 could never pass, yet the filtered run exits 0
		var code = await s.Run(query: ["a"], format: "json");

		code.Should().Be(ExitCode.Ok);
		var json = JsonNode.Parse(s.Out.ToString())!;
		json["gates"]!.AsArray().Should().BeEmpty();
		json["required_ranks"]!["checked"]!.GetValue<int>().Should().Be(1);
		s.Err.ToString().Should().Contain("the gates hold for the whole set, so they are not checked");
	}

	[Test]
	public async Task A_filtered_run_that_includes_a_failed_search_exits_3_like_a_full_run()
	{
		using var s = new Scratch();

		var code = await s.Run(tags: ["typeahead"]);

		code.Should().Be(ExitCode.Io);
		s.Searched.Should().BeEquivalentTo("a", "d");
	}

	[Test]
	public async Task Failed_reruns_the_queries_that_errored_missed_their_rank_or_found_nothing()
	{
		using var s = new Scratch();
		await s.Run();
		s.Searched.Clear();

		var code = await s.Run(failed: "mix.t.results.yaml");

		// b missed its rank, c found nothing relevant, d errored; a passed
		s.Searched.Should().BeEquivalentTo("b", "c", "d");
		code.Should().Be(ExitCode.Io);
		ResultsData.Load(s.Path_("mix.t.partial.results.yaml")).Items.Select(i => i.Id).Should().Equal("b", "c", "d");
	}

	[Test]
	public async Task Failed_combines_with_tags()
	{
		using var s = new Scratch();
		await s.Run();
		s.Searched.Clear();

		await s.Run(failed: "mix.t.results.yaml", tags: ["search"]);

		s.Searched.Should().BeEquivalentTo("b", "c");
	}

	[Test]
	public async Task Failed_with_no_failures_says_so_exits_0_and_runs_nothing()
	{
		using var s = new Scratch();
		File.WriteAllText(
			s.Path_("good.results.yaml"),
			"set: mix\ntarget: t\nk: 5\nlabels: human\nqueries: 1\nscorable: 1\nerrors: 0\nscorecard: {ndcg@5: 1}\nresults:\n  - {id: a, first: 1, required_rank: 1, metrics: {ndcg@5: 1}, hits: []}\n"
		);

		var code = await s.Run(failed: "good.results.yaml");

		code.Should().Be(ExitCode.Ok);
		s.Out.ToString().Should().Contain("no failed queries in good.results.yaml");
		s.Searched.Should().BeEmpty();
		Directory.GetFiles(s.Dir, "*.partial.*").Should().BeEmpty();
	}

	[Test]
	public async Task Failed_ignores_ids_that_are_not_in_the_set_with_a_note()
	{
		using var s = new Scratch();
		File.WriteAllText(
			s.Path_("old.results.yaml"),
			"set: mix\ntarget: t\nk: 5\nlabels: human\nqueries: 2\nscorable: 2\nerrors: 0\nscorecard: {ndcg@5: 1}\nresults:\n  - {id: gone, metrics: {ndcg@5: 0}, hits: []}\n  - {id: c, metrics: {ndcg@5: 0}, hits: []}\n"
		);

		var code = await s.Run(failed: "old.results.yaml");

		code.Should().Be(ExitCode.Failed, "c found nothing within its required rank");
		s.Searched.Should().Equal("c");
		s.Err.ToString().Should().Contain("not in the set and ignored: gone");
	}

	[Test]
	public async Task A_failed_file_that_does_not_exist_is_a_usage_error()
	{
		using var s = new Scratch();

		var code = await s.Run(failed: "nope.results.yaml");

		code.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("nope.results.yaml");
		s.Searched.Should().BeEmpty();
	}

	[Test]
	[Arguments("query", "zzz", "not in the set: zzz")]
	[Arguments("tag", "serach", "no query in the set has: serach")]
	[Arguments("tag", "mode:lexical", "depends on the run")]
	public async Task An_unknown_id_or_tag_or_a_mode_tag_exits_2_and_runs_nothing(string kind, string value, string message)
	{
		using var s = new Scratch();

		var code = kind == "query" ? await s.Run(query: [value]) : await s.Run(tags: [value]);

		code.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("error: ").And.Contain(message);
		s.Searched.Should().BeEmpty();
		Directory.GetFiles(s.Dir, "*.results.yaml").Should().BeEmpty();
	}

	[Test]
	public async Task Compare_with_a_target_side_runs_the_subset_and_notes_the_partial_run()
	{
		using var s = new Scratch();

		var code = await s.Cli().CompareAsync(
			"mix.judgements.yaml",
			"t",
			"t",
			null,
			"ndcg@5",
			"all",
			null,
			"text",
			1,
			CancellationToken.None,
			false,
			["typeahead"],
			null,
			null
		);

		code.Should().Be(ExitCode.Ok);
		s.Searched.Should().BeEquivalentTo("a", "d", "a", "d");
		s.Out.ToString().Should().Contain("NOTE: the baseline (2 queries) and the candidate (2 queries) are partial runs");
	}

	[Test]
	public async Task Compare_of_a_full_and_a_partial_results_file_notes_it_and_pairs_by_id()
	{
		using var s = new Scratch();
		await s.Run();
		await s.Run(query: ["a", "b"]);
		s.Out.GetStringBuilder().Clear();

		var code = await s.Cli().CompareAsync(
			null,
			"mix.t.results.yaml",
			"mix.t.partial.results.yaml",
			null,
			"ndcg@5",
			"all",
			null,
			"text",
			1,
			CancellationToken.None,
			false
		);

		code.Should().Be(ExitCode.Ok);
		s
			.Out
			.ToString()
			.Should()
			.Contain("NOTE: the candidate (2 queries) is a partial run")
			.And
			.Contain("over 2 paired queries")
			.And
			.Contain("could not be paired");
	}

	[Test]
	public async Task Compare_rejects_filter_options_when_both_sides_are_results_files()
	{
		using var s = new Scratch();
		await s.Run();

		var code = await s.Cli().CompareAsync(
			null,
			"mix.t.results.yaml",
			"mix.t.results.yaml",
			null,
			null,
			"all",
			null,
			"text",
			1,
			CancellationToken.None,
			false,
			null,
			["a"],
			null
		);

		code.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("both sides are results files");
	}

	[Test]
	public async Task Compare_with_failed_and_no_failures_runs_nothing_and_exits_0()
	{
		using var s = new Scratch();
		File.WriteAllText(
			s.Path_("good.results.yaml"),
			"set: mix\ntarget: t\nk: 5\nlabels: human\nqueries: 1\nscorable: 1\nerrors: 0\nscorecard: {ndcg@5: 1}\nresults:\n  - {id: a, first: 1, metrics: {ndcg@5: 1}, hits: []}\n"
		);

		var code = await s.Cli().CompareAsync(
			"mix.judgements.yaml",
			"good.results.yaml",
			"t",
			null,
			null,
			"all",
			null,
			"text",
			1,
			CancellationToken.None,
			false,
			null,
			null,
			"good.results.yaml"
		);

		code.Should().Be(ExitCode.Ok);
		s.Out.ToString().Should().Contain("no failed queries in good.results.yaml");
		s.Searched.Should().BeEmpty();
	}

	private sealed class NoChat : IChatClient
	{
		public string Model => "fake";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken) => Task.FromResult("[]");
	}

	[Test]
	public async Task Judge_searches_and_counts_only_the_selected_queries_in_a_dry_run()
	{
		using var s = new Scratch();
		var judge = new LlmJudge(new NoChat());

		// each of a, b and c returns documents without a rating for the others; d fails to search and is not counted
		var all = await s.Cli(judge).JudgeAsync("mix.judgements.yaml", "t", null, null, null, 10, true, 1, CancellationToken.None);
		var allText = s.Out.ToString();
		s.Out.GetStringBuilder().Clear();
		s.Searched.Clear();

		var some = await s.Cli(judge).JudgeAsync("mix.judgements.yaml", "t", null, null, null, 10, true, 1, CancellationToken.None, ["search"], ["b"], null);

		all.Should().BeOneOf(ExitCode.Ok, ExitCode.Io);
		some.Should().BeOneOf(ExitCode.Ok, ExitCode.Io);
		s.Searched.Should().Equal("b");
		allText.Should().Contain("documents need a label");
		s.Out.ToString().Should().Contain("documents need a label").And.NotBe(allText);
	}

	[Test]
	public async Task Judge_with_failed_and_no_failures_sends_and_searches_nothing()
	{
		using var s = new Scratch();
		File.WriteAllText(
			s.Path_("good.results.yaml"),
			"set: mix\ntarget: t\nk: 5\nlabels: human\nqueries: 1\nscorable: 1\nerrors: 0\nscorecard: {ndcg@5: 1}\nresults:\n  - {id: a, first: 1, metrics: {ndcg@5: 1}, hits: []}\n"
		);

		var code = await s.Cli(new LlmJudge(new NoChat())).JudgeAsync(
			"mix.judgements.yaml",
			"t",
			null,
			null,
			null,
			10,
			false,
			1,
			CancellationToken.None,
			null,
			null,
			"good.results.yaml"
		);

		code.Should().Be(ExitCode.Ok);
		s.Out.ToString().Should().Contain("no failed queries in good.results.yaml");
		s.Searched.Should().BeEmpty();
		File.Exists(s.Path_("mix.llm.yaml")).Should().BeFalse();
	}
}
