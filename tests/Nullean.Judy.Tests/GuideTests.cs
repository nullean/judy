using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Cli.Ui;
using Nullean.Judy.Configuration;
using Nullean.Judy.Docs;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

/// <summary>judy guide reads its stage from the files, keeps the person's answers, and asks the Elastic docs only with consent.</summary>
public class GuideTests
{
	private const string Starter = "{\n  \"size\": \"{{size}}\",\n  \"query\": {\"multi_match\": {\"query\": \"{{query}}\", \"fields\": [\"title\"]}}\n}\n";
	private const string Draft =
		"{\"size\": \"{{size}}\", \"query\": {\"multi_match\": {\"query\": \"{{query}}\", \"type\": \"best_fields\", \"fields\": [\"title^3\", \"body\"]}}}";

	private static string Project()
	{
		var dir = Path.Combine(Path.GetTempPath(), "judy-guide-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(Path.Combine(dir, "queries"));
		File.WriteAllText(
			Path.Combine(dir, "judy.yaml"),
			"clusters:\n  live: {url: \"env:ES_URL\"}\ntargets:\n  lexical:\n    dsl: {cluster: live, index: docs, file: queries/lexical.json}\ndocs: {id: _id, title: title, text: [body]}\njudge: {provider: anthropic}\n"
		);
		File.WriteAllText(Path.Combine(dir, "queries", "lexical.json"), Starter);
		return dir;
	}

	private sealed class Docs(DocsOutcome<string> answer) : IElasticDocs
	{
		public List<string> Asked { get; } = [];

		public Task<DocsOutcome<string>> AskAsync(string question, CancellationToken cancellationToken)
		{
			Asked.Add(question);
			return Task.FromResult(answer);
		}

		public Task<DocsOutcome<IReadOnlyList<DocsPage>>> SearchAsync(string query, int size, CancellationToken cancellationToken) =>
			Task.FromResult(DocsOutcome.Down<IReadOnlyList<DocsPage>>("not used"));

		public Task<DocsOutcome<string>> ReadAsync(string path, CancellationToken cancellationToken) => Task.FromResult(DocsOutcome.Down<string>("not used"));
	}

	private sealed class Chat(string answer) : IChatClient
	{
		public string Model => "fake";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken) => Task.FromResult(answer);
	}

	private static (JudyCli Cli, StringWriter Out) Cli(string dir, string chatAnswer)
	{
		var output = new StringWriter();
		return (new JudyCli(output, new StringWriter(), dir, _ => null, createChat: (_, _, _, _) => new Chat(chatAnswer)), output);
	}

	[Test]
	public void The_stage_is_read_from_the_files_in_order()
	{
		var empty = Path.Combine(Path.GetTempPath(), "judy-guide-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(empty);
		JudyCli.DetectStage(empty).Should().Be(GuideStage.SetUp);

		var dir = Project();
		JudyCli.DetectStage(dir).Should().Be(GuideStage.Queries);

		File.WriteAllText(Path.Combine(dir, "docs.judgements.yaml"), "name: docs\nk: 10\nqueries:\n  - {id: a, q: shoes}\n");
		JudyCli.DetectStage(dir).Should().Be(GuideStage.Judge);

		File.WriteAllText(Path.Combine(dir, "docs.judgements.yaml"), "name: docs\nk: 10\nqueries:\n  - {id: a, q: shoes, ratings: {p1: 3}}\n");
		JudyCli.DetectStage(dir).Should().Be(GuideStage.Improve);
	}

	[Test]
	public void The_answers_survive_a_round_trip_and_a_missing_file_is_an_empty_state()
	{
		var dir = Project();
		GuideState.Load(dir).Should().Be(new GuideState());

		new GuideState("For shoppers: \"find\" shoes\nfast.", "docs", "static", "eis", false).Save(dir);

		GuideState.Load(dir).Should().Be(new GuideState("For shoppers: \"find\" shoes\nfast.", "docs", "static", "eis", false));
	}

	[Test]
	public async Task A_person_who_says_no_sends_nothing_to_the_Elastic_docs()
	{
		var dir = Project();
		var docs = new Docs(DocsOutcome.Ok("use multi_match"));
		var (cli, _) = Cli(dir, Draft);
		var ui = new PlainUi(new StringWriter(), new StringReader("n\n"));

		await cli.GuideDocsRequestAsync(ui, docs, dir, new GuideState("brief"), CancellationToken.None);

		docs.Asked.Should().BeEmpty();
		File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")).Should().Be(Starter);
		GuideState.Load(dir).DocsAllowed.Should().BeFalse();
	}

	[Test]
	public async Task The_person_sees_the_question_before_it_is_sent_and_it_names_no_index_or_field()
	{
		var dir = Project();
		var docs = new Docs(DocsOutcome.Ok("use multi_match"));
		var (cli, _) = Cli(dir, Draft);
		var shown = new StringWriter();
		var ui = new PlainUi(shown, new StringReader("y\ny\n"));

		await cli.GuideDocsRequestAsync(ui, docs, dir, new GuideState("brief", "secret-index"), CancellationToken.None);

		shown.ToString().Should().Contain(JudyCli.DocsQuestions[0]);
		docs.Asked.Should().Equal(JudyCli.DocsQuestions[0]);
		docs.Asked[0].Should().NotContain("secret-index").And.NotContain("brief");
	}

	[Test]
	public async Task A_draft_that_cannot_run_or_docs_that_are_down_keep_the_starter_request()
	{
		var dir = Project();
		var down = new Docs(DocsOutcome.Down<string>("timed out"));
		var (cli, output) = Cli(dir, Draft);
		var ui = new PlainUi(output, new StringReader("y\n"));
		await cli.GuideDocsRequestAsync(ui, down, dir, new GuideState("brief"), CancellationToken.None);
		output.ToString().Should().Contain("did not answer (timed out)");
		File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")).Should().Be(Starter);

		// a draft that drops {{query}} cannot run
		var bad = "{\"query\": {\"match_all\": {}}}";
		var (cli2, output2) = Cli(dir, bad);
		await cli2.GuideDocsRequestAsync(
			new PlainUi(output2, new StringReader("y\n")),
			new Docs(DocsOutcome.Ok("x")),
			dir,
			new GuideState("brief"),
			CancellationToken.None
		);
		output2.ToString().Should().Contain("cannot run").And.Contain("never uses {{query}}");
		File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")).Should().Be(Starter);
	}

	[Test]
	public async Task A_good_draft_replaces_the_request_after_a_yes_and_the_starter_is_kept()
	{
		var dir = Project();
		var (cli, output) = Cli(dir, "Here you go:\n```json\n" + Draft + "\n```");
		var ui = new PlainUi(output, new StringReader("y\ny\n"));

		await cli.GuideDocsRequestAsync(ui, new Docs(DocsOutcome.Ok("use multi_match")), dir, new GuideState("brief"), CancellationToken.None);

		File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")).Should().Contain("title^3");
		File.ReadAllText(Path.Combine(dir, "queries", "lexical.starter.json")).Should().Be(Starter);
	}

	private const string Alternative =
		"""[{"name":"title-boost","rationale":"titles win","template":{"size":"{{size}}","query":{"multi_match":{"query":"{{query}}","fields":["title^3","body"]}}}}]""";

	private static string RatedProject()
	{
		var dir = Project();
		var rows = string.Concat(Enumerable.Range(1, 8).Select(i => $"  - q: query {i}\n    id: q{i}\n    ratings: {{/good: 3}}\n"));
		File.WriteAllText(Path.Combine(dir, "docs.judgements.yaml"), $"name: docs\nk: 3\nqueries:\n{rows}");
		return dir;
	}

	private static SearchOutcome Hits(params string[] ids) => new([.. ids.Select(i => new Hit(i, "T " + i, "text of " + i, null))], "{}");

	private static JudyCli Measuring(string dir, StringWriter output, string chatAnswer, string[] variantReturns) =>
		new(
			output,
			new StringWriter(),
			dir,
			_ => null,
			(_, t) => new DelegateTarget(t.Name, (_, _) => Task.FromResult(Hits("/bad", "/good"))),
			null,
			(_, _, _, _) => new Chat(chatAnswer),
			(_, _, n, _) => new DelegateTarget(n, (_, _) => Task.FromResult(Hits(variantReturns)))
		);

	[Test]
	public async Task An_alternative_that_beats_the_current_request_on_unseen_queries_is_adopted_only_after_a_yes()
	{
		var dir = RatedProject();
		var output = new StringWriter();
		var cli = Measuring(dir, output, Alternative, ["/good"]);

		await cli.GuideAlternativesAsync(
			new PlainUi(output, new StringReader("y\ny\ny\n")),
			new Docs(DocsOutcome.Ok("boost titles")),
			dir,
			CancellationToken.None
		);

		output.ToString().Should().Contain("better on both");
		File.Exists(Path.Combine(dir, "queries", "alternatives", "title-boost.json")).Should().BeTrue();
		File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")).Should().Contain("title^3");
		File.ReadAllText(Path.Combine(dir, "queries", "lexical.json.before-title-boost")).Should().Be(Starter);
		File.ReadAllText(Path.Combine(dir, ".judy", "journal.md")).Should().Contain("Adopted title-boost");
	}

	[Test]
	public async Task A_yes_to_the_docs_and_a_no_to_adopting_changes_nothing_but_writes_the_alternative_to_disk()
	{
		var dir = RatedProject();
		var output = new StringWriter();
		var cli = Measuring(dir, output, Alternative, ["/good"]);

		await cli.GuideAlternativesAsync(
			new PlainUi(output, new StringReader("y\nn\n")),
			new Docs(DocsOutcome.Ok("boost titles")),
			dir,
			CancellationToken.None
		);

		File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")).Should().Be(Starter);
		File.Exists(Path.Combine(dir, "queries", "alternatives", "title-boost.json")).Should().BeTrue();
	}

	[Test]
	public async Task An_alternative_that_is_no_better_is_reported_and_never_offered()
	{
		var dir = RatedProject();
		var output = new StringWriter();
		var cli = Measuring(dir, output, Alternative, ["/bad", "/good"]);

		await cli.GuideAlternativesAsync(new PlainUi(output, new StringReader("y\n")), new Docs(DocsOutcome.Ok("boost titles")), dir, CancellationToken.None);

		output.ToString().Should().Contain("No alternative is better").And.NotContain("Adopt ");
		File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")).Should().Be(Starter);
	}

	private sealed class RecordingChat(string answer) : IChatClient
	{
		public List<string> Systems { get; } = [];

		public string Model => "fake";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
		{
			Systems.Add(system);
			return Task.FromResult(answer);
		}
	}

	private const string TpufStarter = """{"rank_by":["title","BM25","{{query}}"],"limit":"{{size}}"}""";

	private const string TpufAlternative =
		"""[{"name":"two-fields","rationale":"body helps","template":{"rank_by":["Sum",[["title","BM25","{{query}}"],["body","BM25","{{query}}"]]],"limit":"{{size}}"}}]""";

	[Test]
	public async Task A_turbopuffer_target_gets_alternatives_written_for_turbopuffer_and_the_elastic_docs_are_not_asked()
	{
		var dir = RatedProject();
		File.WriteAllText(
			Path.Combine(dir, "judy.yaml"),
			"connections:\n  live: {backend: turbopuffer, region: \"env:R\", api_key: \"env:K\"}\ntargets:\n  lexical:\n    tpuf: {connection: live, namespace: docs, file: queries/lexical.json}\ndocs: {id: _id, title: title, text: [body]}\njudge: {provider: anthropic}\n"
		);
		File.WriteAllText(Path.Combine(dir, "queries", "lexical.json"), TpufStarter);
		var output = new StringWriter();
		var chat = new RecordingChat(TpufAlternative);
		var cli = new JudyCli(
			output,
			new StringWriter(),
			dir,
			_ => null,
			(_, t) => new DelegateTarget(t.Name, (_, _) => Task.FromResult(Hits("/bad", "/good"))),
			null,
			(_, _, _, _) => chat,
			(_, _, n, _) => new DelegateTarget(n, (_, _) => Task.FromResult(Hits("/good")))
		);
		var docs = new Docs(DocsOutcome.Ok("must not be asked"));

		await cli.GuideAlternativesAsync(new PlainUi(output, new StringReader("y\ny\n")), docs, dir, CancellationToken.None);

		docs.Asked.Should().BeEmpty();
		chat.Systems.Should().ContainSingle().Which.Should().Contain("Turbopuffer").And.NotContain("Elasticsearch");
		output.ToString().Should().Contain("better on both");
		File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")).Should().Contain("Sum");
		File.ReadAllText(Path.Combine(dir, ".judy", "journal.md")).Should().Contain("Adopted two-fields from the judge model");
	}

	[Test]
	public async Task Set_up_on_turbopuffer_names_its_variables_and_writes_nothing_when_they_are_not_set()
	{
		var dir = Path.Combine(Path.GetTempPath(), "judy-guide-" + Guid.NewGuid().ToString("N")[..8]);
		Directory.CreateDirectory(dir);
		var output = new StringWriter();
		var cli = new JudyCli(output, new StringWriter(), dir, _ => null);

		var ok = await cli.GuideSetUpAsync(
			new PlainUi(output, new StringReader("2\nMY_REGION\nMY_KEY\n")),
			new Docs(DocsOutcome.Ok("unused")),
			dir,
			new GuideState(),
			CancellationToken.None
		);

		ok.Should().BeFalse();
		var text = output.ToString();
		text.Should().Contain("TURBOPUFFER_REGION and TURBOPUFFER_API_KEY are not both set").And.Contain("Nothing was written");
		text.Should().NotContain("Elasticsearch cluster URL").And.NotContain("ES_URL");
		File.Exists(Path.Combine(dir, "judy.yaml")).Should().BeFalse();
	}

	[Test]
	public async Task A_person_who_declined_the_docs_is_not_asked_for_alternatives()
	{
		var dir = RatedProject();
		new GuideState(DocsAllowed: false).Save(dir);
		var docs = new Docs(DocsOutcome.Ok("x"));

		await Measuring(dir, new StringWriter(), Alternative, ["/good"]).GuideAlternativesAsync(
			new PlainUi(new StringWriter(), new StringReader("y\n")),
			docs,
			dir,
			CancellationToken.None
		);

		docs.Asked.Should().BeEmpty();
	}

	[Test]
	public async Task Improve_with_no_judgement_set_says_what_to_do_instead_of_failing()
	{
		var dir = Project();
		var text = new StringWriter();
		var json = new StringWriter();

		(await new JudyCli(text, new StringWriter(), dir, _ => null).ImproveAsync(null, null, null, "text", 1, CancellationToken.None)).Should().Be(
			ExitCode.Ok
		);
		(await new JudyCli(json, new StringWriter(), dir, _ => null).ImproveAsync(null, null, null, "json", 1, CancellationToken.None)).Should().Be(
			ExitCode.Ok
		);

		text.ToString().Should().Contain("judy guide").And.Contain("no judgement set yet");
		json.ToString().Should().Contain("judy guide");
	}

	[Test]
	public async Task Init_points_at_the_guide_and_says_when_the_Anthropic_judge_has_no_key()
	{
		var dir = Path.Combine(Path.GetTempPath(), "judy-init-" + Guid.NewGuid().ToString("N")[..8]);
		var mapping = Path.Combine(Path.GetTempPath(), "judy-map-" + Guid.NewGuid().ToString("N")[..8] + ".json");
		File.WriteAllText(mapping, "{\"docs\":{\"mappings\":{\"properties\":{\"title\":{\"type\":\"text\"},\"body\":{\"type\":\"text\"}}}}}");
		var output = new StringWriter();

		var code = await new JudyCli(output, new StringWriter(), dir, _ => null).InitAsync(
			"docs",
			null,
			null,
			"live",
			mapping,
			null,
			false,
			CancellationToken.None
		);

		code.Should().Be(ExitCode.Ok);
		output.ToString().Should().Contain("ANTHROPIC_API_KEY is not set").And.Contain("judy guide");
	}

	[Test]
	public async Task Init_run_by_the_guide_leaves_the_judge_note_and_the_next_line_to_the_guide()
	{
		var dir = Path.Combine(Path.GetTempPath(), "judy-init-" + Guid.NewGuid().ToString("N")[..8]);
		var mapping = Path.Combine(Path.GetTempPath(), "judy-map-" + Guid.NewGuid().ToString("N")[..8] + ".json");
		File.WriteAllText(mapping, "{\"docs\":{\"mappings\":{\"properties\":{\"title\":{\"type\":\"text\"}}}}}");
		var output = new StringWriter();

		await new JudyCli(output, new StringWriter(), dir, _ => null).InitAsync(
			"docs",
			null,
			null,
			"live",
			mapping,
			null,
			false,
			CancellationToken.None,
			null,
			true
		);

		output.ToString().Should().Contain("wrote ").And.NotContain("ANTHROPIC_API_KEY").And.NotContain("next:");
	}

	[Test]
	public async Task With_no_input_the_guide_takes_defaults_stops_where_a_person_is_needed_and_sends_nothing()
	{
		var dir = Path.Combine(Path.GetTempPath(), "judy-guide-" + Guid.NewGuid().ToString("N")[..8]);
		var output = new StringWriter();
		var docs = new Docs(DocsOutcome.Ok("x"));

		var code = await new JudyCli(output, new StringWriter(), dir, _ => null).GuideAsync(
			null,
			new PlainUi(output, TextReader.Null, interactive: false),
			docs,
			TextReader.Null,
			CancellationToken.None
		);

		code.Should().Be(ExitCode.Ok);
		output.ToString().Should().Contain("are not set").And.Contain("Nothing was written");
		docs.Asked.Should().BeEmpty();
		File.Exists(Path.Combine(dir, "judy.yaml")).Should().BeFalse();
	}

	private sealed class Recording(string answer) : IChatClient
	{
		public List<string> Prompts { get; } = [];

		public string Model => "rec";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
		{
			Prompts.Add(user);
			return Task.FromResult(answer);
		}
	}

	[Test]
	public void Every_shipped_recipe_is_a_request_that_can_run()
	{
		Nullean.Judy.Knowledge.SearchRecipes.All.Should().HaveCountGreaterThan(4);
		foreach (var recipe in Nullean.Judy.Knowledge.SearchRecipes.All)
			Nullean.Judy.Advising.Suggester.Check("dsl", recipe.Request).Should().BeNull(recipe.Name);
		Nullean.Judy.Knowledge.SearchRecipes.All.Select(r => r.Name).Should().OnlyHaveUniqueItems();
	}

	[Test]
	public async Task The_first_request_is_drafted_from_the_recipes_even_when_the_docs_are_declined_or_down()
	{
		foreach (var answers in new[] { "n\ny\n", "y\ny\n" })
		{
			var dir = Project();
			var chat = new Recording(Draft);
			var output = new StringWriter();
			var cli = new JudyCli(output, new StringWriter(), dir, _ => null, createChat: (_, _, _, _) => chat);
			var docs = new Docs(DocsOutcome.Down<string>("timed out"));

			await cli.GuideDocsRequestAsync(new PlainUi(output, new StringReader(answers)), docs, dir, new GuideState("brief"), CancellationToken.None);

			chat
				.Prompts
				.Should()
				.ContainSingle()
				.Which
				.Should()
				.Contain("Recipe hybrid-rrf")
				.And
				.Contain("Recipe title-boost")
				.And
				.NotContain("Advice from the Elastic docs");
			File.ReadAllText(Path.Combine(dir, "queries", "lexical.json")).Should().Contain("title^3");
		}
	}

	[Test]
	public async Task Advice_from_the_docs_is_added_to_the_prompt_when_the_person_allows_it()
	{
		var dir = Project();
		var chat = new Recording(Draft);
		var output = new StringWriter();
		var cli = new JudyCli(output, new StringWriter(), dir, _ => null, createChat: (_, _, _, _) => chat);

		await cli.GuideDocsRequestAsync(
			new PlainUi(output, new StringReader("y\ny\n")),
			new Docs(DocsOutcome.Ok("use cross_fields")),
			dir,
			new GuideState("brief"),
			CancellationToken.None
		);

		chat.Prompts.Single().Should().Contain("Advice from the Elastic docs:\nuse cross_fields").And.Contain("Recipe semantic");
	}

	private static (string Dir, string Set) PendingProject(int zeros, int threes)
	{
		var dir = RatedProject();
		var set = Path.Combine(dir, "docs.judgements.yaml");
		var labels = Enumerable
			.Range(0, zeros)
			.Select(n => new LlmLabel("q1", $"/z{n}", 0, "m", "v1", $"z{n:000}", "no", "t", "s"))
			.Concat(Enumerable.Range(0, threes).Select(n => new LlmLabel("q1", $"/t{n}", 3, "m", "v1", $"t{n:000}", "yes", "t", "s")));
		new JudgeCache(labels).Save(JudgeCache.PathFor(set));
		return (dir, set);
	}

	[Test]
	public async Task A_sample_the_person_agrees_with_lets_the_rest_of_that_grade_be_approved_in_bulk()
	{
		var (dir, set) = PendingProject(40, 4);
		var output = new StringWriter();
		var cli = new JudyCli(output, new StringWriter(), dir, _ => null);
		// the sample is 24: 20 of grade 0 and the 4 of grade 3, all approved; then a yes to the bulk approval
		var sampleAnswers = string.Concat(Enumerable.Repeat("a\n", 24));

		await cli.GuideJudgeAsync(new PlainUi(output, new StringReader("y\ny\n")), dir, new StringReader(sampleAnswers), CancellationToken.None);

		var cache = JudgeCache.Load(JudgeCache.PathFor(set));
		cache.Entries.Count(e => e.Status == LabelStatus.Approved).Should().Be(44);
		cache.Entries.Should().NotContain(e => e.Status == LabelStatus.Pending);
		output.ToString().Should().Contain("safe to approve in bulk");
	}

	[Test]
	public async Task A_grade_the_person_disagrees_with_too_often_is_never_approved_in_bulk()
	{
		var (dir, set) = PendingProject(40, 4);
		var output = new StringWriter();
		var cli = new JudyCli(output, new StringWriter(), dir, _ => null);
		var sampleAnswers = string.Concat(["r\n", "a\n", "r\n", "a\n", "r\n", "a\n", "a\n", "a\n"]) + string.Concat(Enumerable.Repeat("a\n", 16));

		await cli.GuideJudgeAsync(new PlainUi(output, new StringReader("y\ny\ny\n")), dir, new StringReader(sampleAnswers), CancellationToken.None);

		var cache = JudgeCache.Load(JudgeCache.PathFor(set));
		cache.Entries.Count(e => e.Status == LabelStatus.Pending).Should().Be(20);
		cache.Entries.Count(e => e.Status == LabelStatus.Rejected).Should().Be(3);
		output.ToString().Should().Contain("the model is wrong too often");
	}

	[Test]
	public void The_sample_gives_every_grade_the_model_gave_room_to_reach_the_bar()
	{
		var labels = Enumerable.Range(0, 100).Select(n => new LlmLabel("q", $"/{n}", n % 4, "m", "v", $"k{n}", null, null, null)).ToList();

		JudyCli.SampleSize(labels).Should().Be(48);
		JudyCli.SampleSize(labels.Take(10)).Should().Be(10);
	}
}
