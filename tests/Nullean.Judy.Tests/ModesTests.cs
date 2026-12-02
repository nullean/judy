using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Comparing;
using Nullean.Judy.Configuration;
using Nullean.Judy.Modes;
using Nullean.Judy.Running;
using Nullean.Judy.Scoring;

namespace Nullean.Judy.Tests;

public class ModesTests
{
	private static readonly HashSet<string> Semantic = ["body_semantic"];

	[Test]
	[Arguments("""{"query":{"multi_match":{"query":"x","fields":["title^2","body"]}}}""", "lexical")]
	[Arguments("""{"query":{"match":{"title":{"query":"x"}}}}""", "lexical")]
	[Arguments("""{"query":{"query_string":{"query":"x"}}}""", "lexical")]
	[Arguments("""{"query":{"semantic":{"field":"body_semantic","query":"x"}}}""", "semantic")]
	[Arguments("""{"knn":{"field":"v","query_vector":[1],"k":5,"num_candidates":10}}""", "semantic")]
	[Arguments("""{"query":{"sparse_vector":{"field":"f","inference_id":"e","query":"x"}}}""", "semantic")]
	[Arguments("""{"query":{"match":{"body_semantic":"x"}}}""", "semantic")]
	[Arguments("""{"query":{"multi_match":{"query":"x","fields":["title","body_semantic^2"]}}}""", "hybrid")]
	[Arguments("""{"query":{"bool":{"should":[{"match":{"title":"x"}},{"semantic":{"field":"s","query":"x"}}]}}}""", "hybrid")]
	[Arguments("""{"retriever":{"rrf":{"retrievers":[{"standard":{"query":{"match":{"title":"x"}}}},{"knn":{"field":"v","query_vector":[1],"k":1,"num_candidates":2}}]}}}""", "hybrid")]
	[Arguments("""{"query":{"bool":{"filter":[{"term":{"a":"b"}},{"range":{"n":{"gt":1}}}]}}}""", "unknown")]
	[Arguments("""{"query":"FROM docs METADATA _score | WHERE MATCH(title, ?query) | LIMIT ?size"}""", "lexical")]
	[Arguments("""{"query":"FROM docs | WHERE MATCH(body_semantic, ?query) | LIMIT 5"}""", "semantic")]
	[Arguments("""{"query":"FROM docs | WHERE KNN(vec, ?q) | LIMIT 5"}""", "semantic")]
	[Arguments("""{"query":"FROM docs | WHERE KNN(vec, ?q) OR MATCH(title, ?query)"}""", "hybrid")]
	[Arguments("""{"query":"FROM docs | WHERE QSTR(?query) | LIMIT 5"}""", "lexical")]
	[Arguments("""{"query":"FROM docs | WHERE x > 1 | LIMIT 5"}""", "unknown")]
	[Arguments("not json", "unknown")]
	public void Detect_reads_the_mode_from_the_request(string request, string expected) => ModeDetector.Detect(request, Semantic).Should().Be(expected);

	[Test]
	public void Without_semantic_fields_a_match_is_lexical_and_a_missing_request_is_unknown()
	{
		ModeDetector.Detect("""{"query":{"match":{"body_semantic":"x"}}}""").Should().Be("lexical");
		ModeDetector.Detect(null, Semantic).Should().Be("unknown");
		ModeDetector.Detect("", Semantic).Should().Be("unknown");
	}

	[Test]
	[Arguments("x", "words:1")]
	[Arguments("  two  words ", "words:2")]
	[Arguments("three words here", "words:3+")]
	[Arguments("a b c d e", "words:3+")]
	public void Words_tag_buckets_by_whitespace_separated_words(string query, string tag) => QueryModes.WordsTag(query).Should().Be(tag);

	// --- the run and the scorecard carry the mode ---

	private static Model.JudgementSet Set() =>
		Model.JudgementSet.Parse(
			"name: s\nk: 3\nqueries:\n  - {q: one, id: a, tags: [mine], ratings: {/x: 3}}\n  - {q: two words, id: b, ratings: {/x: 3}}\n  - {q: now three words, id: c, ratings: {/x: 3}}\n"
		);

	[Test]
	public async Task A_run_records_the_detected_mode_and_a_declared_mode_wins()
	{
		var set = Set();
		var target = new DelegateTarget(
			"t",
			(r, _) => Task.FromResult(
				r.QueryId == "c"
					? new SearchOutcome([new Hit("/x", null, null, null)], """{"query":{"match":{"title":"x"}}}""", "semantic")
					: new SearchOutcome([new Hit("/x", null, null, null)], """{"query":{"match":{"title":"x"}}}""")
			)
		);

		var run = await SetRunner.RunAsync(set, target, Model.IdNormalizer.None, new RunOptions(), CancellationToken.None);

		run.Queries.Select(q => q.Mode).Should().Equal("lexical", "lexical", "semantic");
		var card = Scorecard.Compute(set, run, LabelBook.Create(set, Model.IdNormalizer.None, null, false));
		var tags = card.ByTag.Select(t => t.Key).ToList();
		tags.Should().Contain(["mine", "words:1", "words:2", "words:3+", "mode:lexical", "mode:semantic"]);
		card.ByTag.Single(t => t.Key == "mode:lexical").Value.Queries.Should().Be(2);
		var data = ResultsData.From(run, card, "human");
		ResultsData.Parse(data.ToYaml()).Items.Select(i => i.Mode).Should().Equal("lexical", "lexical", "semantic");
	}

	[Test]
	public async Task A_hidden_request_adds_no_mode_tag()
	{
		var set = Set();
		var run = await SetRunner.RunAsync(
			set,
			new DelegateTarget("t", (_, _) => Task.FromResult(new SearchOutcome([new Hit("/x", null, null, null)], null))),
			Model.IdNormalizer.None,
			new RunOptions(),
			CancellationToken.None
		);

		Scorecard
			.Compute(set, run, LabelBook.Create(set, Model.IdNormalizer.None, null, false))
			.ByTag
			.Select(t => t.Key)
			.Should()
			.NotContain(k => k.StartsWith("mode:", StringComparison.Ordinal));
	}

	// --- the maths of the mode analysis, by hand ---

	private static ResultsData Data(string target, string mode, params (string Id, string Q, double Score, string? Mode)[] rows) =>
		new()
		{
			Set = "s",
			Target = target,
			K = 10,
			Labels = "human",
			Queries = rows.Length,
			Scorable = rows.Length,
			Errors = 0,
			Scorecard = new Dictionary<string, double> { ["ndcg@10"] = rows.Average(r => r.Score) },
			Items =
			[
				.. rows.Select(r => new ResultItem(r.Id, r.Q, null, null, 1, new Dictionary<string, double> { ["ndcg@10"] = r.Score }, [], r.Mode ?? mode))
			],
		};

	[Test]
	public void Oracle_buckets_and_router_regret_match_the_hand_computed_values()
	{
		// query:      a(1 word)  b(1 word)  c(3 words)  d(3 words)
		// lexical:      1.0        0.2        0.4         0.5
		// semantic:     0.5        0.8        0.9         0.5
		var lexical = Data("lex", "lexical", ("a", "x", 1.0, null), ("b", "y", 0.2, null), ("c", "a b c", 0.4, null), ("d", "d e f", 0.5, null));
		var semantic = Data("sem", "semantic", ("a", "x", 0.5, null), ("b", "y", 0.8, null), ("c", "a b c", 0.9, null), ("d", "d e f", 0.5, null));
		// the router goes semantic for everything of 2+ words... here: lexical for a, b (wrong for b), semantic for c, d
		var router = Data(
			"router",
			"x",
			("a", "x", 1.0, "lexical"),
			("b", "y", 0.2, "lexical"),
			("c", "a b c", 0.9, "semantic"),
			("d", "d e f", 0.5, "semantic")
		);

		var report = ModeAnalysis.Compute([lexical, semantic], router, "ndcg@10");

		// means: lex (1+.2+.4+.5)/4=0.525, sem (.5+.8+.9+.5)/4=0.675; oracle (1+.8+.9+.5)/4=0.8; router (1+.2+.9+.5)/4=0.65
		report.Targets.Select(t => Math.Round(t.Mean, 6)).Should().Equal(0.525, 0.675);
		report.Oracle.Should().BeApproximately(0.8, 1e-12);
		report.BestSingle.Should().Be("sem");
		report.Router!.Mean.Should().BeApproximately(0.65, 1e-12);
		report.Router.RegretVsOracle.Should().BeApproximately(0.15, 1e-12);
		report.Router.GainOverBestSingle.Should().BeApproximately(-0.025, 1e-12);
		// only b was routed to a mode that did worse than the other one
		report.Router.WrongChoices.Should().Be(1);
		report.Router.Judged.Should().Be(4);
		report.Router.ByMode.Select(m => (m.Mode, m.Queries)).Should().Equal(("lexical", 2), ("semantic", 2));
		var one = report.Buckets.Single(b => b.Bucket == "words:1");
		one.Queries.Should().Be(2);
		one.Means["lex"].Should().BeApproximately(0.6, 1e-12);
		one.Means["sem"].Should().BeApproximately(0.65, 1e-12);
		one.Best.Should().Be("sem");
		one.Oracle.Should().BeApproximately(0.9, 1e-12);
		report.Buckets.Single(b => b.Bucket == "words:3+").Best.Should().Be("sem");
		ModeAnalysis.Text(report).Should().Contain("wrong mode chosen for 1 of 4").And.Contain("oracle");
	}

	[Test]
	public void The_analysis_needs_two_runs_and_notes_a_router_it_cannot_see_into()
	{
		var a = Data("a", "lexical", ("q", "x", 1, null));
		var act = () => ModeAnalysis.Compute([a], null, "ndcg@10");
		act.Should().Throw<InvalidOperationException>();

		var b = Data("b", "semantic", ("q", "x", 0.5, null));
		var blind = new ResultsData
		{
			Set = "s",
			Target = "r",
			K = 10,
			Labels = "human",
			Queries = 1,
			Scorable = 1,
			Errors = 0,
			Scorecard = a.Scorecard,
			Items = [new ResultItem("q", "x", null, null, 1, new Dictionary<string, double> { ["ndcg@10"] = 1 }, [], null)]
		};
		ModeAnalysis.Compute([a, b], blind, "ndcg@10").Notes.Should().Contain(n => n.Contains("no mode"));
	}

	[Test]
	public void Compare_warns_when_the_sides_judged_very_different_shares_of_their_results()
	{
		ResultsData Side(string name, double judged) =>
			new()
			{
				Set = "s",
				Target = name,
				K = 5,
				Labels = "human",
				Queries = 1,
				Scorable = 1,
				Errors = 0,
				Scorecard = new Dictionary<string, double> { ["ndcg@5"] = 0.5, ["judged@5"] = judged },
				Items = [new ResultItem("q", "x", null, null, 1, new Dictionary<string, double> { ["ndcg@5"] = 0.5, ["judged@5"] = judged }, [])],
			};

		Comparison.Compute(Side("a", 0.9), Side("b", 0.3), "ndcg@5").JudgedWarning.Should().Contain("judy judge").And.Contain("90%").And.Contain("30%");
		Comparison.Compute(Side("a", 0.9), Side("b", 0.85), "ndcg@5").JudgedWarning.Should().BeNull();
	}

	[Test]
	public async Task The_modes_command_runs_targets_and_prints_the_comparison()
	{
		var dir = Directory.CreateTempSubdirectory("judy-modes-").FullName;
		try
		{
			File.WriteAllText(
				Path.Combine(dir, "judy.yaml"),
				"targets:\n  lexical: {run: {file: x.run}}\n  semantic: {run: {file: x.run}}\n  router: {run: {file: x.run}}\n"
			);
			File.WriteAllText(Path.Combine(dir, "x.run"), "");
			File.WriteAllText(
				Path.Combine(dir, "s.judgements.yaml"),
				"name: s\nk: 2\nqueries:\n  - {q: aa, id: a, ratings: {/good: 3}}\n  - {q: bb cc dd, id: b, ratings: {/good: 3}}\n"
			);

			ISearchTarget Make(JudyConfig c, TargetConfig t) =>
				new DelegateTarget(t.Name, (r, _) =>
				{
					var good = t.Name == "semantic" || (t.Name == "router" && r.QueryId == "b") || (t.Name == "lexical" && r.QueryId == "a");
					var mode = t.Name == "router" ? (r.QueryId == "b" ? "semantic" : "lexical") : t.Name;
					return Task.FromResult(new SearchOutcome(good ? [new Hit("/good", null, null, null)] : [new Hit("/bad", null, null, null)], null, mode));
				});

			var output = new StringWriter();
			var cli = new JudyCli(output, new StringWriter(), dir, _ => null, Make);

			var code = await cli.ModesAsync("s.judgements.yaml", ["lexical", "semantic"], "router", null, null, "all", "text", 1, CancellationToken.None);

			code.Should().Be(ExitCode.Ok);
			// lexical gets a only, semantic both, the router a (lexical) and b (semantic): 0.5, 1.0, 1.0
			output
				.ToString()
				.Should()
				.Contain("lexical")
				.And
				.Contain("1.000")
				.And
				.Contain("words:1")
				.And
				.Contain("words:3+")
				.And
				.Contain("wrong mode chosen for 0 of 2");

			var few = new StringWriter();
			(await new JudyCli(output, few, dir, _ => null, Make).ModesAsync(
				"s.judgements.yaml",
				["lexical"],
				null,
				null,
				null,
				"all",
				"text",
				1,
				CancellationToken.None
			)).Should().Be(ExitCode.Usage);
			few.ToString().Should().Contain("at least two");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public async Task The_modes_command_reports_a_target_whose_queries_failed_instead_of_scoring_it_zero()
	{
		var dir = Directory.CreateTempSubdirectory("judy-modes-").FullName;
		try
		{
			File.WriteAllText(
				Path.Combine(dir, "judy.yaml"),
				"targets:\n  lexical: {run: {file: x.run}}\n  semantic: {run: {file: x.run}}\n  router: {run: {file: x.run}}\n"
			);
			File.WriteAllText(Path.Combine(dir, "x.run"), "");
			File.WriteAllText(Path.Combine(dir, "s.judgements.yaml"), "name: s\nk: 2\nqueries:\n  - {q: aa, id: a, ratings: {/good: 3}}\n");

			ISearchTarget Make(JudyConfig c, TargetConfig t) =>
				new DelegateTarget(
					t.Name,
					(_, _) => t.Name == "router"
						? throw new InvalidOperationException("The query builder command './router.sh' could not be started")
						: Task.FromResult(new SearchOutcome([new Hit("/good", null, null, null)], null, t.Name))
				);

			var output = new StringWriter();
			var error = new StringWriter();

			var code = await new JudyCli(output, error, dir, _ => null, Make).ModesAsync(
				"s.judgements.yaml",
				["lexical", "semantic"],
				"router",
				null,
				null,
				"all",
				"text",
				1,
				CancellationToken.None
			);

			code.Should().Be(ExitCode.Io);
			error.ToString().Should().Contain("router: 1 of 1 queries failed").And.Contain("could not be started");
			output.ToString().Should().BeEmpty();
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public void Semantic_fields_come_from_the_configuration()
	{
		var config = JudyConfig.Parse("modes:\n  semantic_fields: [body_semantic, title_semantic]\n", ".");

		config.SemanticFields.Should().BeEquivalentTo(["body_semantic", "title_semantic"]);
		JudyConfig.Parse("", ".").SemanticFields.Should().BeEmpty();
	}
}
