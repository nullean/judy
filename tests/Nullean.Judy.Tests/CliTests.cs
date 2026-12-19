using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

/// <summary>Drives the commands end to end in a scratch folder, with TREC run files as the targets so no cluster is needed.</summary>
public class CliTests
{
	private const string Set =
		"""
		name: fruit
		k: 5
		gates:
		  candidate: {ndcg@5: 0.7, success@1: 0.5}
		  baseline: {success@1: 0.5}
		queries:
		  - q: yellow fruit
		    id: q1
		    ratings: {/banana: 3, /lemon: 2, /apple: 0}
		  - q: red fruit
		    id: q2
		    ratings: {/apple: 3, /cherry: 3, /banana: 0}
		  - q: citrus
		    id: q3
		    ratings: {/lemon: 3, /orange: 3}
		""";

	private const string Baseline =
		"q1 Q0 /apple 1 9 b\nq1 Q0 /lemon 2 8 b\nq1 Q0 /banana 3 7 b\nq2 Q0 /banana 1 9 b\nq2 Q0 /apple 2 8 b\nq3 Q0 /pear 1 9 b\nq3 Q0 /lemon 2 8 b\n";

	private const string Candidate =
		"q1 Q0 /banana 1 9 c\nq1 Q0 /lemon 2 8 c\nq2 Q0 /apple 1 9 c\nq2 Q0 /cherry 2 8 c\nq3 Q0 /lemon 1 9 c\nq3 Q0 /orange 2 8 c\n";

	private const string Config = "targets:\n  baseline: {run: {file: baseline.run}}\n  candidate: {run: {file: candidate.run}}\n";

	private sealed class Scratch : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();

		public Scratch(string config = Config)
		{
			File.WriteAllText(Path.Combine(Dir, "fruit.judgements.yaml"), Set);
			File.WriteAllText(Path.Combine(Dir, "baseline.run"), Baseline);
			File.WriteAllText(Path.Combine(Dir, "candidate.run"), Candidate);
			File.WriteAllText(Path.Combine(Dir, "judy.yaml"), config);
		}

		public JudyCli Cli(
			Func<string, string?>? env = null,
			Func<Nullean.Judy.Configuration.JudyConfig, Nullean.Judy.Configuration.TargetConfig, ISearchTarget>? target = null,
			Func<Nullean.Judy.Configuration.JudyConfig, string?, string?, LlmJudge>? judge = null
		) => new(Out, Err, Dir, env ?? (_ => null), target, judge);

		public string Read(string name) => File.ReadAllText(Path.Combine(Dir, name));

		public void Dispose() => Directory.Delete(Dir, true);
	}

	[Test]
	public async Task Run_scores_hand_computed_values_and_writes_results()
	{
		using var s = new Scratch();

		var code = await s.Cli().RunAsync("fruit.judgements.yaml", "baseline", null, null, "json", "all", null, 2, CancellationToken.None);

		// baseline gate success@1 >= 0.5 is breached: no query has a relevant first hit
		code.Should().Be(ExitCode.Failed);
		var json = JsonNode.Parse(s.Out.ToString())!;
		// q1 dcg = 3/log2(3) + 7/log2(4) = 5.3928; ideal = 7 + 3/log2(3) = 8.8928 -> 0.6064; q2 and q3 as in the docs example
		json["scorecard"]!["success@1"]!.GetValue<double>().Should().Be(0);
		json["scorecard"]!["success@3"]!.GetValue<double>().Should().Be(1);
		json["scorecard"]!["ndcg@5"]!.GetValue<double>().Should().BeApproximately(0.4601, 1e-3);
		json["gates"]![0]!["passed"]!.GetValue<bool>().Should().BeFalse();
		File.Exists(Path.Combine(s.Dir, "fruit.baseline.results.yaml")).Should().BeTrue();
	}

	[Test]
	public async Task A_passing_run_exits_zero()
	{
		using var s = new Scratch();

		var code = await s.Cli().RunAsync("fruit.judgements.yaml", "candidate", null, null, "text", "all", null, 2, CancellationToken.None);

		code.Should().Be(ExitCode.Ok);
		s.Out.ToString().Should().Contain("ndcg@5     1.000").And.Contain("ok   ndcg@5");
	}

	[Test]
	public async Task Run_appends_markdown_to_the_github_step_summary()
	{
		using var s = new Scratch();
		var summary = Path.Combine(s.Dir, "summary.md");

		await s.Cli(n => n == "GITHUB_STEP_SUMMARY" ? summary : null).RunAsync(
			"fruit.judgements.yaml",
			"candidate",
			null,
			null,
			"text",
			"all",
			null,
			2,
			CancellationToken.None
		);

		File.ReadAllText(summary).Should().Contain("ndcg@5").And.Contain("|");
	}

	[Test]
	public async Task Compare_of_two_results_files_reports_the_paired_delta_and_can_gate()
	{
		using var s = new Scratch();
		await s.Cli().RunAsync("fruit.judgements.yaml", "baseline", null, null, "text", "all", null, 2, CancellationToken.None);
		await s.Cli().RunAsync("fruit.judgements.yaml", "candidate", null, null, "text", "all", null, 2, CancellationToken.None);
		s.Out.GetStringBuilder().Clear();

		var improved = await s.Cli().CompareAsync(
			null,
			"fruit.baseline.results.yaml",
			"fruit.candidate.results.yaml",
			null,
			null,
			"all",
			0.01,
			"json",
			2,
			CancellationToken.None
		);
		var json = JsonNode.Parse(s.Out.ToString())!;

		improved.Should().Be(ExitCode.Ok);
		json["wins"]!.GetValue<int>().Should().Be(3);
		json["delta"]!.GetValue<double>().Should().BeApproximately(0.5399, 1e-3);
		// exact randomization over 3 pairs: only the all-positive and all-negative sign patterns reach the observed |mean|, 2/8
		json["p_value"]!.GetValue<double>().Should().BeApproximately(0.25, 1e-9);

		// the other way round is a regression past the allowed 0.01
		var regressed = await s.Cli().CompareAsync(
			null,
			"fruit.candidate.results.yaml",
			"fruit.baseline.results.yaml",
			null,
			null,
			"all",
			0.01,
			"text",
			2,
			CancellationToken.None
		);
		regressed.Should().Be(ExitCode.Failed);
	}

	[Test]
	public async Task Run_ends_with_the_command_to_run_next_and_json_stays_clean()
	{
		using var s = new Scratch();

		await s.Cli().RunAsync("fruit.judgements.yaml", "candidate", "judy.yaml", null, "text", "all", null, 2, CancellationToken.None);
		var text = s.Out.ToString();
		s.Out.GetStringBuilder().Clear();
		await s.Cli().RunAsync("fruit.judgements.yaml", "candidate", null, null, "json", "all", null, 2, CancellationToken.None);

		text.Should().Contain("next: judy triage fruit.judgements.yaml --target candidate --config judy.yaml");
		text.Should().Contain("fruit.candidate.results.yaml is now the baseline");
		s.Out.ToString().Should().NotContain("next:");
		JsonNode.Parse(s.Out.ToString()).Should().NotBeNull();
	}

	[Test]
	public async Task Status_runs_a_set_against_the_targets_its_gates_name_and_reports_what_is_broken()
	{
		using var s = new Scratch();

		var code = await s.Cli().StatusAsync(null, null, "judy.yaml", "ndcg@5", "text", 2, CancellationToken.None);
		var text = s.Out.ToString();

		code.Should().Be(ExitCode.Ok);
		text.Should().Contain("baseline").And.Contain("candidate").And.Contain("ndcg@5");
		// baseline puts the wrong page first for q1 and q3, so its gate fails and the run command is offered
		text.Should().Contain("fruit on baseline: 1 gate(s) are not met");
		text.Should().Contain("judy run fruit.judgements.yaml --target baseline --config judy.yaml");
		text.Should().NotContain("fruit on candidate: 1 gate");
		text.Should().Contain("next:");
	}

	[Test]
	public async Task Status_json_has_one_cell_per_set_and_target_and_no_next_line()
	{
		using var s = new Scratch();

		await s.Cli().StatusAsync(null, ["candidate"], "judy.yaml", "ndcg@5", "json", 2, CancellationToken.None);
		var json = JsonNode.Parse(s.Out.ToString())!;

		json["cells"]!.AsArray().Should().HaveCount(1);
		json["cells"]![0]!["target"]!.GetValue<string>().Should().Be("candidate");
		json["cells"]![0]!["success@1"]!.GetValue<double>().Should().BeApproximately(1.0, 1e-9);
		s.Out.ToString().Should().NotContain("next:");
	}

	[Test]
	public async Task Status_warns_about_unjudged_results_only_when_they_can_make_a_miss_false()
	{
		using var s = new Scratch("targets:\n  noisy: {run: {file: noisy.run}}\n  quiet: {run: {file: quiet.run}}\n");
		File.WriteAllText(
			Path.Combine(s.Dir, "noisy.run"),
			"q1 Q0 /zzz 1 9 n\nq1 Q0 /yy 2 8 n\nq1 Q0 /banana 3 7 n\nq2 Q0 /xx 1 9 n\nq2 Q0 /apple 2 8 n\nq3 Q0 /lemon 1 9 n\n"
		);
		File.WriteAllText(
			Path.Combine(s.Dir, "quiet.run"),
			"q1 Q0 /banana 1 9 n\nq1 Q0 /zzz 2 8 n\nq2 Q0 /apple 1 9 n\nq2 Q0 /yy 2 8 n\nq3 Q0 /lemon 1 9 n\nq3 Q0 /xx 2 8 n\n"
		);

		await s.Cli().StatusAsync(null, ["noisy", "quiet"], "judy.yaml", "ndcg@5", "text", 2, CancellationToken.None);
		var text = s.Out.ToString();

		text.Should().Contain("fruit on noisy: 2 misses have unrated pages above");
		text.Should().NotContain("fruit on quiet");
	}

	[Test]
	public async Task Experiment_start_check_adopt_records_the_baseline_pairs_the_queries_and_writes_the_journal()
	{
		using var s = new Scratch();
		File.WriteAllText(Path.Combine(s.Dir, "candidate.run"), Baseline);

		(await s.Cli().ExperimentAsync("start", "boost titles", null, null, ["candidate"], "judy.yaml", "ndcg@5", 2, CancellationToken.None)).Should().Be(
			ExitCode.Ok
		);
		File.WriteAllText(Path.Combine(s.Dir, "candidate.run"), Candidate);
		s.Out.GetStringBuilder().Clear();
		var check = await s.Cli().ExperimentAsync("check", null, null, null, ["candidate"], "judy.yaml", "ndcg@5", 2, CancellationToken.None);

		check.Should().Be(ExitCode.Ok);
		s.Out.ToString().Should().Contain("experiment: boost titles").And.Contain("better").And.Contain("verdict: nothing got significantly worse");
		(await s.Cli().ExperimentAsync("adopt", null, "titles matter more", null, null, "judy.yaml", "ndcg@5", 2, CancellationToken.None)).Should().Be(
			ExitCode.Ok
		);

		var journal = s.Read(Path.Combine(".judy", "journal.md"));
		journal.Should().Contain("adopted: boost titles").And.Contain("titles matter more").And.Contain("experiment: boost titles");
		Directory.Exists(Path.Combine(s.Dir, ".judy", "experiment")).Should().BeFalse();
		// the candidate's results are now the baseline other commands compare against
		Nullean.Judy.Scoring.ResultsData.Load(Path.Combine(s.Dir, "fruit.candidate.results.yaml")).Scorecard["success@1"].Should().BeApproximately(1.0, 1e-9);
	}

	[Test]
	public async Task Experiment_check_with_no_change_finds_no_difference_even_where_the_metrics_do_not_round_cleanly()
	{
		using var s = new Scratch();
		// the baseline run puts a relevant page at rank 2, so ndcg is 1/log2(3): a number the results file stores rounded
		await s.Cli().ExperimentAsync("start", "nothing", null, null, ["baseline"], "judy.yaml", "ndcg@5", 2, CancellationToken.None);
		s.Out.GetStringBuilder().Clear();

		await s.Cli().ExperimentAsync("check", null, null, null, ["baseline"], "judy.yaml", "ndcg@5", 2, CancellationToken.None);

		s.Out.ToString().Should().Contain("0/3/0").And.Contain("0 of 1 cells got significantly better").And.NotContain("WORSE");
	}

	[Test]
	public async Task Experiment_check_refuses_a_change_that_breaks_a_gate_and_reject_keeps_the_baselines()
	{
		using var s = new Scratch();
		await s.Cli().ExperimentAsync("start", "drop the boost", null, null, ["candidate"], "judy.yaml", "ndcg@5", 2, CancellationToken.None);
		File.WriteAllText(Path.Combine(s.Dir, "candidate.run"), Baseline);
		s.Out.GetStringBuilder().Clear();

		var check = await s.Cli().ExperimentAsync("check", null, null, null, ["candidate"], "judy.yaml", "ndcg@5", 2, CancellationToken.None);

		check.Should().Be(ExitCode.Failed);
		s.Out.ToString().Should().Contain("do not adopt yet").And.Contain("a gate that held before the change fails now");
		(await s.Cli().ExperimentAsync("reject", null, "gate broke", null, null, "judy.yaml", "ndcg@5", 2, CancellationToken.None)).Should().Be(ExitCode.Ok);
		s.Read(Path.Combine(".judy", "journal.md")).Should().Contain("rejected: drop the boost").And.Contain("gate broke");
		File.Exists(Path.Combine(s.Dir, "fruit.candidate.results.yaml")).Should().BeFalse();
	}

	[Test]
	public async Task Experiment_refuses_what_makes_no_sense()
	{
		using var s = new Scratch();

		(await s.Cli().ExperimentAsync("adopt", null, null, null, null, "judy.yaml", "ndcg@5", 2, CancellationToken.None)).Should().NotBe(ExitCode.Ok);
		(await s.Cli().ExperimentAsync("start", "one", null, null, ["candidate"], "judy.yaml", "ndcg@5", 2, CancellationToken.None)).Should().Be(ExitCode.Ok);
		(await s.Cli().ExperimentAsync("start", "two", null, null, ["candidate"], "judy.yaml", "ndcg@5", 2, CancellationToken.None)).Should().NotBe(
			ExitCode.Ok
		);
		(await s.Cli().ExperimentAsync("adopt", null, null, null, null, "judy.yaml", "ndcg@5", 2, CancellationToken.None)).Should().NotBe(ExitCode.Ok);

		s.Err.ToString().Should().Contain("No experiment is running").And.Contain("already running").And.Contain("check");
	}

	[Test]
	public async Task Issues_groups_the_real_misses_of_a_target_and_leaves_out_the_unrated_ones()
	{
		using var s = new Scratch();

		var code = await s.Cli().IssuesAsync(null, ["baseline"], "judy.yaml", "text", 8, 2, CancellationToken.None);
		var text = s.Out.ToString();

		code.Should().Be(ExitCode.Ok);
		// baseline ranks a rated relevant page second for q1 and q2; q3 has an unrated page above its hit
		text.Should().Contain("2 real misses in 1 groups").And.Contain("ranked low (ranking), two or three words");
		text.Should().Contain("1 more misses are not real yet");
		text.Should().Contain("judy diagnose fruit.judgements.yaml --target baseline --config judy.yaml");
	}

	[Test]
	public async Task Issues_json_lists_the_queries_of_each_issue()
	{
		using var s = new Scratch();

		await s.Cli().IssuesAsync(null, ["baseline"], "judy.yaml", "json", 8, 2, CancellationToken.None);
		var json = JsonNode.Parse(s.Out.ToString())!;

		json["issues"]!.AsArray().Should().HaveCount(1);
		json["issues"]![0]!["queries"]!.AsArray().Should().HaveCount(2);
		json["not_real"]!.GetValue<int>().Should().Be(1);
	}

	private const string TuneConfig =
		"targets:\n  live:\n    run: {file: baseline.run}\n    params: {boost: \"1\"}\n    knobs: {boost: [2, 3, 4], flat: [a, b]}\n";

	private static string TuneSet() =>
		"name: tune\nk: 3\nqueries:\n" + string.Concat(Enumerable.Range(0, 10).Select(i => $"  - {{q: query {i}, id: q{i}, ratings: {{/good: 3, /bad: 0}}}}\n"));

	private static Nullean.Judy.Running.ISearchTarget BoostTarget(Nullean.Judy.Configuration.TargetConfig c) =>
		new DelegateTarget(
			c.Name,
			(r, _) => Task.FromResult(
				new SearchOutcome(
					int.Parse(r.Params["boost"], System.Globalization.CultureInfo.InvariantCulture) >= 3
						? [new Hit("/good", null, null, null), new Hit("/bad", null, null, null)]
						: [new Hit("/bad", null, null, null), new Hit("/good", null, null, null)],
					null
				)
			)
		);

	[Test]
	public async Task Tune_takes_the_value_that_helps_both_the_training_and_the_held_out_queries_and_keeps_a_knob_that_does_nothing()
	{
		using var s = new Scratch(TuneConfig);
		File.WriteAllText(Path.Combine(s.Dir, "tune.judgements.yaml"), TuneSet());

		var code = await s.Cli(target: (_, c) => BoostTarget(c)).TuneAsync(
			"tune.judgements.yaml",
			"live",
			"judy.yaml",
			null,
			0.3,
			"ndcg@3",
			2,
			CancellationToken.None
		);
		var text = s.Out.ToString();

		code.Should().Be(ExitCode.Ok);
		text.Should().Contain("boost (now 1)").And.Contain("better on both").And.Contain("take boost = 3");
		text.Should().Contain("keep flat: no value is clearly better on both");
		text.Should().Contain("Nothing was changed").And.Contain("boost: 3");
		s.Out.ToString().Should().NotContain("take flat");
	}

	[Test]
	public async Task Tune_shows_a_gain_it_cannot_tell_from_noise_and_does_not_take_it()
	{
		using var s = new Scratch(TuneConfig);
		File.WriteAllText(Path.Combine(s.Dir, "tune.judgements.yaml"), TuneSet());
		var ids = Enumerable.Range(0, 10).Select(i => "q" + i).ToList();
		var (train, held) = Nullean.Judy.Advising.HoldoutSplit.Split(ids, 0.3);
		var trainIds = ids.Where(train.Contains).ToList();
		// at boost 3 the held-out queries and two training queries get the good page first, one training query loses it: a small mean gain, p far above 0.1
		var better = held.Concat(trainIds.Take(2)).ToHashSet();
		var worse = trainIds[2];

		ISearchTarget Target(Nullean.Judy.Configuration.TargetConfig c) =>
			new DelegateTarget(c.Name, (r, _) =>
			{
				var boosted = int.Parse(r.Params["boost"], System.Globalization.CultureInfo.InvariantCulture) >= 3;
				var goodFirst = r.QueryId == worse ? !boosted : better.Contains(r.QueryId!) ? boosted : true;
				return Task.FromResult(
					new SearchOutcome(
						goodFirst
							? [new Hit("/good", null, null, null), new Hit("/bad", null, null, null)]
							: [new Hit("/bad", null, null, null), new Hit("/good", null, null, null)],
						null
					)
				);
			});

		await s.Cli(target: (_, c) => Target(c)).TuneAsync("tune.judgements.yaml", "live", "judy.yaml", ["boost"], 0.3, "ndcg@3", 2, CancellationToken.None);
		var text = s.Out.ToString();

		text.Should().Contain("better on both, but could be noise");
		text.Should().NotContain("take boost");
		text.Should().Contain("keep boost: no value is clearly better");
	}

	private const string SchemaConfig =
		"targets:\n  live:\n    run: {file: baseline.run}\n    schema_knobs: {title.stemming: [true, false], title.k1: [0.9, 1.2]}\n";

	/// <summary>A target whose branches rank the good page first only when stemming is on. It records what judy did to the index.</summary>
	private sealed class BranchingTarget(string? note = null, string current = "false") : ISearchTarget, ISchemaTunable
	{
		public List<string> Branches { get; } = [];
		public List<string> Deleted { get; } = [];
		public Dictionary<string, string>? Applied { get; private set; }
		public string Name => "live";
		public string BranchNote => "A branch costs a flat fee.";

		public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => Task.FromResult(Outcome(false));

		private static SearchOutcome Outcome(bool good) =>
			new(
				good
					? [new Hit("/good", null, null, null), new Hit("/bad", null, null, null)]
					: [new Hit("/bad", null, null, null), new Hit("/good", null, null, null)],
				null
			);

		public Task<IReadOnlyDictionary<string, string>> CurrentSettingsAsync(IReadOnlyList<string> settings, CancellationToken cancellationToken) =>
			Task.FromResult<IReadOnlyDictionary<string, string>>(settings.ToDictionary(k => k, k => k == "title.k1" ? "1.2" : current));

		public Task<SchemaBranch> BranchWithAsync(
			IReadOnlyDictionary<string, string> settings,
			IReadOnlyList<SearchRequest> probes,
			TimeSpan timeout,
			CancellationToken cancellationToken
		)
		{
			var id = "branch-" + string.Join("+", settings.Select(p => p.Key + "=" + p.Value));
			Branches.Add(id);
			var good = settings.GetValueOrDefault("title.stemming") == "true";
			return Task.FromResult(new SchemaBranch(new DelegateTarget(id, (_, _) => Task.FromResult(Outcome(good))), note, () =>
			{
				Deleted.Add(id);
				return ValueTask.CompletedTask;
			}));
		}

		public Task ApplyAsync(IReadOnlyDictionary<string, string> settings, CancellationToken cancellationToken)
		{
			Applied = settings.ToDictionary(p => p.Key, p => p.Value);
			return Task.CompletedTask;
		}

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	private static Task<int> TuneSchema(Scratch s, BranchingTarget target, bool dryRun = false, bool apply = false, string[]? knobs = null) =>
		s.Cli(target: (_, _) => target).TuneAsync(
			"tune.judgements.yaml",
			"live",
			"judy.yaml",
			knobs,
			0.3,
			"ndcg@3",
			2,
			CancellationToken.None,
			schema: true,
			dryRun: dryRun,
			apply: apply
		);

	[Test]
	public async Task Tune_schema_scores_each_value_on_a_branch_deletes_every_branch_and_leaves_the_live_index_alone()
	{
		using var s = new Scratch(SchemaConfig);
		File.WriteAllText(Path.Combine(s.Dir, "tune.judgements.yaml"), TuneSet());
		var target = new BranchingTarget();

		var code = await TuneSchema(s, target);
		var text = s.Out.ToString();

		code.Should().Be(ExitCode.Ok);
		// title.stemming is false now, so only true is tried; title.k1 is 1.2 now, so only 0.9 is tried
		target.Branches.Should().Equal("branch-title.stemming=true", "branch-title.stemming=true+title.k1=0.9");
		target.Deleted.Should().BeEquivalentTo(target.Branches);
		target.Applied.Should().BeNull();
		text.Should().Contain("title.stemming (now false)").And.Contain("better on both").And.Contain("take title.stemming = true");
		text.Should().Contain("keep title.k1: no value is clearly better");
		text.Should().Contain("Nothing was changed on the live index").And.Contain("title.stemming: true");
	}

	[Test]
	public async Task Tune_schema_apply_writes_only_the_settings_that_held_to_the_live_index()
	{
		using var s = new Scratch(SchemaConfig);
		File.WriteAllText(Path.Combine(s.Dir, "tune.judgements.yaml"), TuneSet());
		var target = new BranchingTarget();

		await TuneSchema(s, target, apply: true);

		target.Applied.Should().BeEquivalentTo(new Dictionary<string, string> { ["title.stemming"] = "true" });
		s.Out.ToString().Should().Contain("Applied to the live index").And.Contain("rebuilds in the background");
	}

	[Test]
	public async Task Tune_schema_dry_run_makes_no_branch_and_says_what_it_would_try_and_what_it_costs()
	{
		using var s = new Scratch(SchemaConfig);
		File.WriteAllText(Path.Combine(s.Dir, "tune.judgements.yaml"), TuneSet());
		var target = new BranchingTarget();

		var code = await TuneSchema(s, target, dryRun: true);

		code.Should().Be(ExitCode.Ok);
		target.Branches.Should().BeEmpty();
		target.Applied.Should().BeNull();
		s
			.Out
			.ToString()
			.Should()
			.Contain("2 branches would be made")
			.And
			.Contain("title.stemming (now false): would try true")
			.And
			.Contain("A branch costs a flat fee.");
	}

	[Test]
	public async Task Tune_schema_does_not_take_a_value_when_the_branch_may_not_have_rebuilt()
	{
		using var s = new Scratch(SchemaConfig);
		File.WriteAllText(Path.Combine(s.Dir, "tune.judgements.yaml"), TuneSet());
		var target = new BranchingTarget(note: "no probe search changed within 180s");

		await TuneSchema(s, target, apply: true, knobs: ["title.stemming"]);

		s.Out.ToString().Should().Contain("note: no probe search changed within 180s").And.NotContain("take title.stemming");
		target.Applied.Should().BeNull();
	}

	[Test]
	public async Task Tune_schema_asks_for_schema_knobs_and_refuses_a_target_that_cannot_branch()
	{
		using var none = new Scratch();
		var noKnobs = await none.Cli().TuneAsync("fruit.judgements.yaml", "baseline", "judy.yaml", null, 0.3, null, 2, CancellationToken.None, schema: true);
		noKnobs.Should().Be(ExitCode.Usage);
		none.Err.ToString().Should().Contain("declares no schema_knobs").And.Contain("attribute.setting");

		using var plain = new Scratch(SchemaConfig);
		File.WriteAllText(Path.Combine(plain.Dir, "tune.judgements.yaml"), TuneSet());
		var notTunable = await plain.Cli(target: (_, c) => new DelegateTarget(c.Name, (_, _) => Task.FromResult(new SearchOutcome([], null)))).TuneAsync(
			"tune.judgements.yaml",
			"live",
			"judy.yaml",
			null,
			0.3,
			null,
			2,
			CancellationToken.None,
			schema: true
		);
		notTunable.Should().Be(ExitCode.Usage);
		plain.Err.ToString().Should().Contain("cannot try index settings on a copy");
	}

	[Test]
	public async Task Tune_without_schema_refuses_dry_run_and_apply()
	{
		using var s = new Scratch(TuneConfig);
		File.WriteAllText(Path.Combine(s.Dir, "tune.judgements.yaml"), TuneSet());

		var code = await s.Cli(target: (_, c) => BoostTarget(c)).TuneAsync(
			"tune.judgements.yaml",
			"live",
			"judy.yaml",
			null,
			0.3,
			null,
			2,
			CancellationToken.None,
			apply: true
		);

		code.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("--dry-run and --apply belong to --schema");
	}

	[Test]
	public void A_schema_knob_must_be_named_attribute_dot_setting()
	{
		var act = () => Nullean.Judy.Configuration.JudyConfig.Parse("targets:\n  t:\n    run: {file: a.run}\n    schema_knobs: {stemming: [true]}\n", ".");

		act.Should().Throw<FormatException>().WithMessage("*schema_knobs.stemming*attribute.setting*");
	}

	[Test]
	public async Task Tune_explains_how_to_declare_knobs_when_the_target_has_none()
	{
		using var s = new Scratch();

		var code = await s.Cli().TuneAsync("fruit.judgements.yaml", "baseline", "judy.yaml", null, 0.3, null, 2, CancellationToken.None);

		code.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("declares no knobs").And.Contain("knobs: {name: [value, value]}");
	}

	[Test]
	public async Task Improve_prints_a_plan_from_the_state_and_runs_none_of_its_steps()
	{
		using var s = new Scratch();

		var code = await s.Cli().ImproveAsync(null, ["baseline"], "judy.yaml", "text", 2, CancellationToken.None);
		var text = s.Out.ToString();

		code.Should().Be(ExitCode.Ok);
		text.Should().Contain("nothing below has run").And.Contain("judy issues --config judy.yaml").And.Contain("judy experiment check");
		File.Exists(Path.Combine(s.Dir, "fruit.baseline.diagnosis.md")).Should().BeFalse();
		Directory.Exists(Path.Combine(s.Dir, ".judy")).Should().BeFalse();
	}

	[Test]
	public async Task Improve_run_runs_only_the_free_steps_at_the_start_and_says_where_it_stopped()
	{
		using var s = new Scratch();
		List<string> ran = [];
		var cli = new JudyCli(s.Out, s.Err, s.Dir, _ => null, runStep: (args, _) =>
		{
			ran.Add(string.Join(" ", args));
			return Task.FromResult(0);
		});

		var code = await cli.ImproveAsync(null, ["baseline"], "judy.yaml", "text", 2, CancellationToken.None, run: true);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		ran.Should().Equal("run fruit.judgements.yaml --target baseline --config judy.yaml", "issues --config judy.yaml");
		s.Out.ToString().Should().Contain("--run step 2: judy issues --config judy.yaml").And.Contain("stopped before step 3, which spends model calls");
	}

	[Test]
	public async Task Improve_run_stops_at_a_step_that_fails_and_does_not_run_by_default()
	{
		using var s = new Scratch();
		var calls = 0;

		JudyCli Cli(int exit) =>
			new(s.Out, s.Err, s.Dir, _ => null, runStep: (_, _) =>
			{
				calls++;
				return Task.FromResult(exit);
			});

		await Cli(0).ImproveAsync(null, ["baseline"], "judy.yaml", "text", 2, CancellationToken.None);
		calls.Should().Be(0);

		var code = await Cli(3).ImproveAsync(null, ["baseline"], "judy.yaml", "text", 2, CancellationToken.None, run: true);

		code.Should().Be(3);
		calls.Should().Be(1);
		s.Out.ToString().Should().Contain("--run stopped: step 1 exited with code 3");
		(await Cli(0).ImproveAsync(null, ["baseline"], "judy.yaml", "json", 2, CancellationToken.None, run: true)).Should().Be(ExitCode.Usage);
	}

	[Test]
	public async Task Improve_run_goes_on_after_a_step_that_reports_a_failed_gate()
	{
		using var s = new Scratch();
		List<string> ran = [];
		var cli = new JudyCli(s.Out, s.Err, s.Dir, _ => null, runStep: (args, _) =>
		{
			ran.Add(args[0]);
			return Task.FromResult(ExitCode.Failed);
		});

		var code = await cli.ImproveAsync(null, ["baseline"], "judy.yaml", "text", 2, CancellationToken.None, run: true);

		code.Should().Be(ExitCode.Ok);
		ran.Should().Equal("run", "issues");
		s.Out.ToString().Should().Contain("a gate or a comparison failed. That is its finding");
	}

	private const string ProductMapping =
		"""
		{"products": {"mappings": {"properties": {
		  "sku": {"type": "keyword"},
		  "name": {"type": "text"},
		  "description": {"type": "text"},
		  "category": {"type": "keyword"},
		  "description_semantic": {"type": "semantic_text"}
		}}}}
		""";

	[Test]
	public async Task Init_writes_a_config_that_loads_and_a_template_that_renders_from_a_mapping()
	{
		using var s = new Scratch();
		var dir = Path.Combine(s.Dir, "fresh");
		File.WriteAllText(Path.Combine(s.Dir, "mapping.json"), ProductMapping);

		var code = await s.Cli().InitAsync("products", null, null, "live", "mapping.json", "fresh", false, CancellationToken.None);

		code.Should().Be(ExitCode.Ok);
		var config = Nullean.Judy.Configuration.JudyConfig.Load(Path.Combine(dir, "judy.yaml"));
		config.Targets.Keys.Should().BeEquivalentTo(["lexical", "semantic"]);
		config.Targets["lexical"].Params["title_boost"].Should().Be("3");
		config.Targets["lexical"].Knobs["title_boost"].Should().Contain("5");
		config.Docs.Id.Should().Be("sku");
		config.Docs.Title.Should().Be("name");
		var template = Nullean
			.Judy
			.Targets
			.JsonTemplate
			.Render(
				JsonNode.Parse(File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")))!,
				new Nullean.Judy.Running.SearchRequest("red shoes", 10, new Dictionary<string, string> { ["title_boost"] = "3" })
			);
		template["query"]!["multi_match"]!["query"]!.GetValue<string>().Should().Be("red shoes");
		template["query"]!["multi_match"]!["fields"]!.AsArray().Select(f => f!.GetValue<string>()).Should().Equal("name^3", "description");
		s.Out.ToString().Should().Contain("next:").And.Contain("judy synthesize");
		s.Out.ToString().Should().NotContain("api_key: sk").And.NotContain("Bearer");
	}

	[Test]
	public async Task Init_turns_a_query_log_into_the_first_set_and_points_at_improve()
	{
		using var s = new Scratch();
		File.WriteAllText(Path.Combine(s.Dir, "mapping.json"), ProductMapping);
		File.WriteAllText(Path.Combine(s.Dir, "log.txt"), "red shoes\t5\nblue hat\t2\n");

		var code = await s.Cli().InitAsync("products", null, null, "live", "mapping.json", "fresh", false, CancellationToken.None, "log.txt");

		code.Should().Be(ExitCode.Ok);
		var set = Nullean.Judy.Model.JudgementSet.Load(Path.Combine(s.Dir, "fresh", "products.judgements.yaml"));
		set.Queries.Select(q => q.Q).Should().Equal("red shoes", "blue hat");
		s.Out.ToString().Should().Contain("judy improve").And.Contain("--run");
	}

	[Test]
	public async Task Init_with_a_missing_query_log_writes_nothing()
	{
		using var s = new Scratch();
		File.WriteAllText(Path.Combine(s.Dir, "mapping.json"), ProductMapping);

		var code = await s.Cli().InitAsync("products", null, null, "live", "mapping.json", "fresh", false, CancellationToken.None, "nope.txt");

		code.Should().NotBe(ExitCode.Ok);
		File.Exists(Path.Combine(s.Dir, "fresh", "judy.yaml")).Should().BeFalse();
	}

	[Test]
	public async Task Init_searches_the_fields_named_like_content_before_other_text_fields()
	{
		using var s = new Scratch();
		File.WriteAllText(
			Path.Combine(s.Dir, "mapping.json"),
			"{\"docs\": {\"mappings\": {\"properties\": {\"title\": {\"type\": \"text\"}, \"ai_questions\": {\"type\": \"text\"}, \"ai_extra\": {\"type\": \"text\"}, \"headings\": {\"type\": \"text\"}, \"body\": {\"type\": \"text\"}, \"description\": {\"type\": \"text\"}}}}}"
		);

		await s.Cli().InitAsync("docs", null, null, "live", "mapping.json", "out", false, CancellationToken.None);

		Nullean.Judy.Configuration.JudyConfig.Load(Path.Combine(s.Dir, "out", "judy.yaml")).Docs.Text.Should().Equal("description", "body", "ai_questions");
	}

	[Test]
	public void ImportQueries_merges_case_and_spacing_orders_by_count_and_writes_a_set_without_judgements()
	{
		using var s = new Scratch();
		File.WriteAllText(Path.Combine(s.Dir, "log.txt"), "red shoes\t3\nRed  Shoes\t4\nboots\t5\nsandals\nclogs\t1\n\n");

		var code = s.Cli().ImportQueries("log.txt", "logged", null, 3, 2, 10, false);

		code.Should().Be(ExitCode.Ok);
		var set = JudgementSet.Parse(File.ReadAllText(Path.Combine(s.Dir, "logged.judgements.yaml")));
		set.Queries.Select(q => q.Q).Should().Equal("red shoes", "boots");
		set.Queries.Should().OnlyContain(q => q.Ratings.Count == 0);
	}

	[Test]
	public void ImportQueries_does_not_replace_a_set_without_force_and_rejects_an_empty_log()
	{
		using var s = new Scratch();
		File.WriteAllText(Path.Combine(s.Dir, "log.txt"), "boots\n");
		File.WriteAllText(Path.Combine(s.Dir, "empty.txt"), "\n\n");
		s.Cli().ImportQueries("log.txt", "logged", null, 10, 1, 10, false).Should().Be(ExitCode.Ok);

		s.Cli().ImportQueries("log.txt", "logged", null, 10, 1, 10, false).Should().NotBe(ExitCode.Ok);
		s.Cli().ImportQueries("log.txt", "logged", null, 10, 1, 10, true).Should().Be(ExitCode.Ok);
		s.Cli().ImportQueries("empty.txt", "none", null, 10, 1, 10, false).Should().NotBe(ExitCode.Ok);
	}

	[Test]
	public async Task Init_refuses_to_replace_a_config_and_an_index_with_nothing_to_search()
	{
		using var s = new Scratch();
		File.WriteAllText(Path.Combine(s.Dir, "mapping.json"), "{\"nums\": {\"mappings\": {\"properties\": {\"n\": {\"type\": \"long\"}}}}}");

		(await s.Cli().InitAsync("nums", null, null, "live", "mapping.json", ".", false, CancellationToken.None)).Should().NotBe(ExitCode.Ok);
		File.Delete(Path.Combine(s.Dir, "judy.yaml"));
		(await s.Cli().InitAsync("nums", null, null, "live", "mapping.json", ".", false, CancellationToken.None)).Should().NotBe(ExitCode.Ok);

		s.Err.ToString().Should().Contain("Pass --force").And.Contain("no text field to search");
	}

	[Test]
	public async Task Status_keeps_going_when_one_target_fails_and_exits_with_an_error()
	{
		using var s = new Scratch("targets:\n  baseline: {run: {file: baseline.run}}\n  candidate: {run: {file: missing.run}}\n");

		var code = await s.Cli().StatusAsync(null, null, "judy.yaml", "ndcg@5", "text", 2, CancellationToken.None);

		code.Should().Be(ExitCode.Io);
		s.Out.ToString().Should().Contain("fruit on candidate: the run failed").And.Contain("fruit on baseline");
	}

	[Test]
	public async Task Status_without_sets_says_where_it_looked()
	{
		using var s = new Scratch();
		Directory.CreateDirectory(Path.Combine(s.Dir, "empty"));

		var code = await s.Cli().StatusAsync("empty", null, "judy.yaml", "ndcg@5", "text", 2, CancellationToken.None);

		code.Should().NotBe(ExitCode.Ok);
		s.Err.ToString().Should().Contain("No *.judgements.yaml in");
	}

	[Test]
	public async Task Compare_says_what_to_do_whether_or_not_a_query_got_worse()
	{
		using var s = new Scratch();
		await s.Cli().RunAsync("fruit.judgements.yaml", "baseline", null, null, "text", "all", null, 2, CancellationToken.None);
		await s.Cli().RunAsync("fruit.judgements.yaml", "candidate", null, null, "text", "all", null, 2, CancellationToken.None);
		s.Out.GetStringBuilder().Clear();

		await s.Cli().CompareAsync(
			null,
			"fruit.baseline.results.yaml",
			"fruit.candidate.results.yaml",
			null,
			null,
			"all",
			null,
			"text",
			2,
			CancellationToken.None
		);
		var better = s.Out.ToString();
		s.Out.GetStringBuilder().Clear();
		await s.Cli().CompareAsync(
			null,
			"fruit.candidate.results.yaml",
			"fruit.baseline.results.yaml",
			null,
			null,
			"all",
			null,
			"text",
			2,
			CancellationToken.None
		);
		var worse = s.Out.ToString();

		better.Should().Contain("next: no query got worse");
		worse.Should().Contain("next: read 'most regressed'");
	}

	[Test]
	public async Task Compare_runs_a_side_that_is_a_target_and_needs_the_set()
	{
		using var s = new Scratch();

		var without = await s.Cli().CompareAsync(null, "baseline", "candidate", null, null, "all", null, "text", 2, CancellationToken.None);
		var with = await s.Cli().CompareAsync("fruit.judgements.yaml", "baseline", "candidate", null, null, "all", null, "text", 2, CancellationToken.None);

		without.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("--set");
		with.Should().Be(ExitCode.Ok);
	}

	[Test]
	public async Task Bad_inputs_exit_with_usage_and_a_message()
	{
		using var s = new Scratch();

		(await s.Cli().RunAsync("missing.judgements.yaml", "baseline", null, null, "text", "all", null, 1, CancellationToken.None)).Should().NotBe(ExitCode.Ok);
		(await s.Cli().RunAsync("fruit.judgements.yaml", "nope", null, null, "text", "all", null, 1, CancellationToken.None)).Should().Be(ExitCode.Usage);
		(await s.Cli().RunAsync("fruit.judgements.yaml", "baseline", null, null, "xml", "all", null, 1, CancellationToken.None)).Should().Be(ExitCode.Usage);
		(await s.Cli().RunAsync("fruit.judgements.yaml", "baseline", null, null, "text", "some", null, 1, CancellationToken.None)).Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("error:");
	}

	[Test]
	public async Task Trec_export_then_import_round_trips_the_set_and_a_run_export_is_trec_eval_shaped()
	{
		using var s = new Scratch();

		s.Cli().ExportTrec("fruit.judgements.yaml", "trec").Should().Be(ExitCode.Ok);
		s.Cli().ImportTrec("trec/fruit.topics", "trec/fruit.qrels", "back.judgements.yaml", "fruit", 5).Should().Be(ExitCode.Ok);
		var back = s.Read("back.judgements.yaml");
		back.Should().Contain("yellow fruit").And.Contain("/cherry").And.Contain("k: 5");

		await s.Cli().RunAsync("fruit.judgements.yaml", "candidate", null, null, "text", "all", null, 1, CancellationToken.None);
		s.Cli().ExportRun("fruit.candidate.results.yaml", "out.run").Should().Be(ExitCode.Ok);
		s
			.Read("out.run")
			.ReplaceLineEndings("\n")
			.Split('\n', StringSplitOptions.RemoveEmptyEntries)
			.Should()
			.HaveCount(6)
			.And
			.OnlyContain(l => l.Split(' ').Length == 6);
	}

	[Test]
	public async Task A_judge_run_that_hits_its_call_cap_says_so_without_calling_it_a_failure()
	{
		using var s = new Scratch();

		ISearchTarget Target(Nullean.Judy.Configuration.JudyConfig c, Nullean.Judy.Configuration.TargetConfig t) =>
			new DelegateTarget("fake", (r, _) => Task.FromResult(new SearchOutcome([new Hit("/kiwi", "Kiwi", "A green fruit.", null)], null)));

		var chat = new ScriptedChat("""[{"doc":"d1","grade":3,"reason":"x"}]""");

		var code = await s.Cli(target: Target, judge: (c, p, m) => new LlmJudge(chat)).JudgeAsync(
			"fruit.judgements.yaml",
			"candidate",
			null,
			null,
			null,
			1,
			false,
			1,
			CancellationToken.None
		);

		code.Should().Be(ExitCode.Ok, "a cap is the run doing what it was told");
		chat.Prompts.Should().HaveCount(1);
		s.Out.ToString().Should().Contain("queries were left unjudged because --max-calls 1 was reached");
		s.Err.ToString().Should().NotContain("failed:");
	}

	[Test]
	public async Task Review_says_once_what_is_judged_what_the_keys_do_and_what_each_grade_means()
	{
		using var s = new Scratch();

		ISearchTarget Target(Nullean.Judy.Configuration.JudyConfig c, Nullean.Judy.Configuration.TargetConfig t) =>
			new DelegateTarget("fake", (r, _) => Task.FromResult(new SearchOutcome([new Hit("/kiwi", "Kiwi", "A green fruit.", null)], null)));

		var chat = new ScriptedChat("""[{"doc":"d1","grade":1,"reason":"green"}]""");
		await s.Cli(target: Target, judge: (c, p, m) => new LlmJudge(chat)).JudgeAsync(
			"fruit.judgements.yaml",
			"candidate",
			null,
			null,
			null,
			10,
			false,
			1,
			CancellationToken.None
		);
		s.Out.GetStringBuilder().Clear();

		s.Cli().Review("fruit.judgements.yaml", null, new StringReader("s\ns\ns\ns\n"));

		var text = s.Out.ToString();
		text.Should().Contain("is this page a good answer?").And.Contain("a  approve").And.Contain("r  reject").And.Contain("--calibrate");
		text.Should().Contain("says 1 (partly relevant)");
		text.Split("is this page a good answer?").Length.Should().Be(2, "the guide is printed once, not before every label");
	}

	[Test]
	public async Task Judge_labels_unjudged_hits_into_the_cache_and_review_promotes_them()
	{
		using var s = new Scratch();

		ISearchTarget Target(Nullean.Judy.Configuration.JudyConfig c, Nullean.Judy.Configuration.TargetConfig t) =>
			new DelegateTarget(
				"fake",
				(r, _) => Task.FromResult(
					new SearchOutcome([new Hit("/banana", "Banana", "A yellow fruit.", null), new Hit("/kiwi", "Kiwi", "A green fruit.", null)], null)
				)
			);

		var chat = new ScriptedChat("""[{"doc":"d1","grade":3,"reason":"yellow"}]""");

		LlmJudge Judge(Nullean.Judy.Configuration.JudyConfig c, string? p, string? m) => new(chat);

		var code = await s.Cli(target: Target, judge: Judge).JudgeAsync(
			"fruit.judgements.yaml",
			"candidate",
			null,
			null,
			null,
			10,
			false,
			1,
			CancellationToken.None
		);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		s.Out.ToString().Should().Contain("next: judy review fruit.judgements.yaml").And.Contain("judy triage fruit.judgements.yaml --target candidate");
		// /banana is human-rated in q1, so only /kiwi needs a label; the prompt must carry the query and never a request or score
		chat.Prompts.Should().NotBeEmpty();
		chat.Prompts.Should().OnlyContain(p => !p.Contains("score", StringComparison.OrdinalIgnoreCase) && !p.Contains("_search", StringComparison.Ordinal));
		var cache = s.Read("fruit.llm.yaml");
		cache.Should().Contain("/kiwi");
		var calls = chat.Prompts.Count;

		// a second run is served from the cache: no new calls
		await s.Cli(target: Target, judge: Judge).JudgeAsync("fruit.judgements.yaml", "candidate", null, null, null, 10, false, 1, CancellationToken.None);
		chat.Prompts.Count.Should().Be(calls);

		s.Cli().Review("fruit.judgements.yaml", null, new StringReader("a\na\na\n")).Should().Be(ExitCode.Ok);
		s.Read("fruit.llm.yaml").Should().Contain("approved");
	}

	[Test]
	public async Task Judge_pools_several_targets_so_a_document_two_of_them_return_is_counted_once()
	{
		using var s = new Scratch();
		var created = 0;

		ISearchTarget Target(Nullean.Judy.Configuration.JudyConfig c, Nullean.Judy.Configuration.TargetConfig t)
		{
			var hits = created++ == 0 ? new[] { "/kiwi", "/fig" } : ["/fig", "/lime"];
			return new DelegateTarget("fake", (r, _) => Task.FromResult(new SearchOutcome([.. hits.Select(h => new Hit(h, h, "text", null))], null)));
		}

		LlmJudge Judge(Nullean.Judy.Configuration.JudyConfig c, string? p, string? m) => new(new ScriptedChat("[]"));

		var code = await s.Cli(target: Target, judge: Judge).JudgePooledAsync(
			"fruit.judgements.yaml",
			["baseline", "candidate"],
			null,
			null,
			null,
			10,
			true,
			1,
			CancellationToken.None
		);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		// three queries, each with {kiwi, fig, lime}: nine, not the twelve a sum of the two targets would say
		s.Out.ToString().Should().Contain("pooled 2 targets: baseline, candidate").And.Contain("9 documents need a label");
	}

	[Test]
	public async Task Dry_run_sends_nothing()
	{
		using var s = new Scratch();
		var chat = new ScriptedChat("[]");

		var code = await s.Cli(
			target: (_, _) => new DelegateTarget(
				"fake",
				(_, _) => Task.FromResult(new SearchOutcome([new Hit("/kiwi", "Kiwi", "A green fruit.", null)], null))
			),
			judge: (_, _, _) => new LlmJudge(chat)
		).JudgeAsync("fruit.judgements.yaml", "candidate", null, null, null, 10, true, 1, CancellationToken.None);

		code.Should().Be(ExitCode.Ok);
		chat.Prompts.Should().BeEmpty();
		s.Out.ToString().Should().Contain("Nothing was sent");
		File.Exists(Path.Combine(s.Dir, "fruit.llm.yaml")).Should().BeFalse();
	}

	private sealed class ScriptedChat(string answer) : IChatClient
	{
		public List<string> Prompts { get; } = [];

		public string Model => "fake-model";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
		{
			Prompts.Add(user);
			return Task.FromResult(answer);
		}
	}
}
