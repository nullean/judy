using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Advising;
using Nullean.Judy.Cli;
using Nullean.Judy.Configuration;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;

namespace Nullean.Judy.Tests;

public class AdvisingTests
{
	private const string Template = """{"query":{"match":{"title":"{{query}}"}}}""";

	[Test]
	public void Holdout_split_is_deterministic_disjoint_and_sized()
	{
		var ids = Enumerable.Range(1, 20).Select(i => $"q{i}").ToList();

		var (train, held) = HoldoutSplit.Split(ids, 0.3);
		var (train2, held2) = HoldoutSplit.Split(ids.AsEnumerable().Reverse(), 0.3);

		held.Count.Should().Be(6);
		train.Count.Should().Be(14);
		train.Intersect(held).Should().BeEmpty();
		held.Should().BeEquivalentTo(held2);
		train.Should().BeEquivalentTo(train2);
	}

	[Test]
	public void Holdout_split_has_no_holdout_for_tiny_sets_or_zero_fraction()
	{
		HoldoutSplit.Split(["a", "b", "c"], 0.5).Holdout.Should().BeEmpty();
		HoldoutSplit.Split(["a", "b", "c", "d"], 0).Holdout.Should().BeEmpty();
		var (train, held) = HoldoutSplit.Split(["a", "b", "c", "d"], 0.99);
		train.Should().NotBeEmpty();
		held.Should().NotBeEmpty();
	}

	[Test]
	public void Parse_accepts_dsl_variants_as_objects_or_strings_inside_a_code_fence()
	{
		var answer =
			"""
			Here you go:
			```json
			[{"name":"Boost the title!","rationale":"titles matter","template":{"query":{"match":{"title":{"query":"{{query}}","boost":3}}}}},
			 {"name":"as text","rationale":"r","template":"{\"query\":{\"match\":{\"body\":\"{{query}}\"}},\"size\":\"{{size}}\"}"}]
			```
			""";

		var variants = Suggester.Parse(answer, "dsl", Template, out var rejected);

		rejected.Should().BeEmpty();
		variants.Select(v => v.Name).Should().Equal("boost-the-title", "as-text");
		variants[0].Template.Should().Contain("\"boost\": 3");
	}

	[Test]
	public void Parse_reads_the_array_when_the_text_around_it_holds_brackets()
	{
		var answer =
			"""
			Variant [1] boosts the title, as the failing queries [see above] suggest.
			[{"name":"boost-title","rationale":"titles matter","template":{"query":{"match":{"title":{"query":"{{query}}","boost":3}}}}}]
			Note: keep the weights in [0, 1] when you adopt it.
			""";

		var variants = Suggester.Parse(answer, "dsl", Template, out _);

		variants.Select(v => v.Name).Should().Equal("boost-title");
	}

	[Test]
	public void Parse_drops_variants_that_cannot_run_or_ignore_the_query()
	{
		var answer =
			"""
			[{"name":"bad-json","template":"{nope"},
			 {"name":"no-query-clause","template":{"size":3}},
			 {"name":"ignores-user-text","template":{"query":{"match":{"title":"fixed"}}}},
			 {"name":"unknown-placeholder","template":{"query":{"match":{"title":"{{query}} {{secret}}"}}}},
			 {"name":"same","template":{"query":{"match":{"title":"{{query}}"}}}},
			 {"name":"no-template"},
			 {"name":"fine","template":{"query":{"match":{"title":"{{query}}"}},"size":"{{size}}","x":"{{params.boost}}"}}]
			""";

		var variants = Suggester.Parse(answer, "dsl", Template, out var rejected);

		variants.Select(v => v.Name).Should().Equal("fine");
		rejected.Should().HaveCount(6);
		rejected.Should().Contain(r => r.Contains("unknown placeholder")).And.Contain(r => r.Contains("identical"));
	}

	[Test]
	public void Parse_checks_esql_variants()
	{
		var answer =
			"""
			[{"name":"ok","rationale":"r","template":"FROM docs METADATA _score | WHERE MATCH(title, ?query) | LIMIT ?size"},
			 {"name":"no-from","template":"ROW a = 1"},
			 {"name":"no-query","template":"FROM docs | LIMIT ?size"}]
			""";

		var variants = Suggester.Parse(answer, "esql", "FROM docs METADATA _score | WHERE MATCH(body, ?query) | LIMIT ?size", out var rejected);

		variants.Should().ContainSingle().Which.Name.Should().Be("ok");
		rejected.Should().HaveCount(2);
	}

	[Test]
	public void Parse_rejects_an_answer_without_json()
	{
		var act = () => Suggester.Parse("I cannot help", "dsl", Template, out _);
		act.Should().Throw<SuggestFormatException>();
	}

	[Test]
	public void The_diagnose_prompt_shows_the_request_hits_and_missing_documents()
	{
		var failure = new FailedQuery(
			"q1",
			"text analysis",
			"wants the how-to",
			0.5,
			2,
			"""{"query":{"match":{"title":"text analysis"}}}""",
			[new FailedHit(1, "? /ref", "/ref", "Reference", "all the analyzers")],
			[new MissingDoc("/howto", 3, "How to", "step by step", true), new MissingDoc("/ghost", 2, null, null, false)]
		);

		var prompt = Diagnoser.BuildPrompt(new DiagnoseContext("s", "t", "dsl", Template, "ndcg@10", 0.5, [failure]));

		prompt.Should().Contain("Request sent:").And.Contain("\"title\":\"text analysis\"").And.Contain("all the analyzers");
		prompt.Should().Contain("[3] /howto - How to").And.Contain("(not found in the index");
		prompt.Should().Contain("wants the how-to").And.Contain(Template);
	}

	[Test]
	public void The_index_summary_lists_fields_with_analysis_and_the_settings_that_affect_scoring()
	{
		var mapping =
			JsonNode.Parse(
				"""
			{"docs":{"mappings":{"dynamic":"strict","properties":{
			  "title":{"type":"text","analyzer":"english","fields":{"raw":{"type":"keyword","ignore_above":256}}},
			  "body_semantic":{"type":"semantic_text","inference_id":".elser-2-elastic"},
			  "meta":{"properties":{"lang":{"type":"keyword"}}}}}}}
			"""
			)!;
		var settings =
			JsonNode.Parse(
				"""{"docs":{"settings":{"index":{"uuid":"abc","creation_date":"1","number_of_shards":"3","analysis":{"analyzer":{"my":{"type":"custom"}}}}}}}"""
			)!;

		var text = Nullean.Judy.Elasticsearch.IndexSummary.Summarize(mapping, settings);

		text.Should().Contain("Index docs").And.Contain("dynamic: \"strict\"");
		text.Should().Contain("title: text analyzer=english").And.Contain("title.raw: keyword ignore_above=256");
		text.Should().Contain("body_semantic: semantic_text inference_id=.elser-2-elastic").And.Contain("meta.lang: keyword");
		text.Should().Contain("number_of_shards: 3").And.Contain("\"my\"");
		text.Should().NotContain("uuid").And.NotContain("creation_date");
	}

	private static (JsonObject Mapping, JsonObject Settings) Indices(int indices, int fields)
	{
		var mapping = new JsonObject();
		var settings = new JsonObject();
		for (var i = 0; i < indices; i++)
		{
			var properties = new JsonObject();
			for (var f = 0; f < fields; f++)
				properties[$"field_{f}"] = new JsonObject { ["type"] = "text", ["analyzer"] = "standard" };
			mapping[$"idx-{i}"] = new JsonObject { ["mappings"] = new JsonObject { ["properties"] = properties } };
			settings[$"idx-{i}"] = new JsonObject();
		}

		return (mapping, settings);
	}

	[Test]
	public void The_index_summary_describes_at_most_three_indices()
	{
		var (mapping, settings) = Indices(5, 3);

		var text = Nullean.Judy.Elasticsearch.IndexSummary.Summarize(mapping, settings);

		text.Should().Contain("Index idx-0").And.Contain("Index idx-2").And.NotContain("Index idx-3");
		text.Should().Contain("2 more indices match");
	}

	[Test]
	public void The_index_summary_is_cut_at_the_length_cap_and_says_so()
	{
		var (mapping, settings) = Indices(1, 400);

		var text = Nullean.Judy.Elasticsearch.IndexSummary.Summarize(mapping, settings);

		text.Length.Should().BeLessThan(Nullean.Judy.Elasticsearch.IndexSummary.MaxChars + 100);
		text.Should().Contain("the summary was cut");
	}

	[Test]
	public void The_prompts_carry_the_index_summary_only_when_there_is_one()
	{
		const string info = "Index docs\n  fields:\n    title: text analyzer=english";

		var with = Suggester.BuildPrompt("dsl", Template, "ndcg@10", 0.5, [], 2, info);
		var without = Suggester.BuildPrompt("dsl", Template, "ndcg@10", 0.5, [], 2);
		var diagnose = Diagnoser.BuildPrompt(new DiagnoseContext("s", "t", "dsl", Template, "ndcg@10", 0.5, [], info));

		with.Should().Contain("Index mapping and settings").And.Contain("title: text analyzer=english");
		diagnose.Should().Contain("title: text analyzer=english");
		without.Should().NotContain("Index mapping");
		Suggester.SystemPrompt("dsl").Should().Contain("the index mapping");
	}

	// --- end to end with a scripted model and delegate targets ---

	private sealed class Scratch : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-adv-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();

		public Scratch(string kind = "dsl", int queries = 8)
		{
			File.WriteAllText(
				Path.Combine(Dir, "judy.yaml"),
				kind == "dsl"
					? "clusters: {c: {url: \"http://es.test\"}}\ntargets: {t: {dsl: {cluster: c, index: i, file: q.json}}}\n"
					: "targets: {r: {run: {file: x.run}}}\n"
			);
			File.WriteAllText(Path.Combine(Dir, "q.json"), Template);
			File.WriteAllText(Path.Combine(Dir, "x.run"), "");
			var rows = string.Concat(Enumerable.Range(1, queries).Select(i => $"  - q: query {i}\n    id: q{i}\n    ratings: {{/good: 3, /other: 1}}\n"));
			File.WriteAllText(Path.Combine(Dir, "s.judgements.yaml"), $"name: s\nk: 3\nqueries:\n{rows}");
		}

		public JudyCli Cli(
			Func<JudyConfig, TargetConfig, ISearchTarget> target,
			IChatClient chat,
			Func<JudyConfig, TargetConfig, string, string, ISearchTarget>? variant = null
		) => new(Out, Err, Dir, _ => null, target, null, (_, _, _, _) => chat, variant);

		public void Dispose() => Directory.Delete(Dir, true);
	}

	private static SearchOutcome Hits(params string[] ids) => new([.. ids.Select(i => new Hit(i, "T " + i, "text of " + i, null))], """{"request":"sent"}""");

	/// <summary>A judge that grades every document it is shown 3, whatever their number.</summary>
	private sealed class EveryDocIsRight : IChatClient
	{
		public List<string> Prompts { get; } = [];

		public string Model => "scripted-judge";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
		{
			Prompts.Add(user);
			var count = System.Text.RegularExpressions.Regex.Matches(user, @"^\[d\d+\]$", System.Text.RegularExpressions.RegexOptions.Multiline).Count;
			return Task.FromResult("[" + string.Join(",", Enumerable.Range(1, count).Select(i => $$"""{"doc":"d{{i}}","grade":3,"reason":"matches"}""")) + "]");
		}
	}

	/// <summary>Answers each call with the next scripted answer; the last one repeats.</summary>
	private sealed class Scripted(params string[] answers) : IChatClient
	{
		public List<(string System, string User)> Calls { get; } = [];

		public string Model => "scripted";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
		{
			Calls.Add((system, user));
			return Task.FromResult(answers[Math.Min(Calls.Count - 1, answers.Length - 1)]);
		}
	}

	private sealed class Chat(string answer) : IChatClient
	{
		public List<(string System, string User)> Calls { get; } = [];

		public string Model => "scripted";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
		{
			Calls.Add((system, user));
			return Task.FromResult(answer);
		}
	}

	private sealed class Weak(IReadOnlyList<Hit> missing) : ISearchTarget, IDocLookup
	{
		public string Name => "t";

		public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => Task.FromResult(Hits("/bad", "/other"));

		public Task<IReadOnlyList<Hit>> LookupAsync(IReadOnlyList<string> ids, CancellationToken cancellationToken) => Task.FromResult(missing);

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	[Test]
	public async Task Diagnose_sends_the_request_hits_and_fetched_missing_documents_and_writes_the_answer()
	{
		using var s = new Scratch();
		var chat = new Chat("Your title match misses /good.");
		var weak = new Weak([new Hit("/good", "Good page", "the full text of the good page", null)]);

		var code = await s.Cli((_, _) => weak, chat).DiagnoseAsync(
			"s.judgements.yaml",
			"t",
			null,
			null,
			2,
			null,
			null,
			null,
			null,
			false,
			1,
			CancellationToken.None
		);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		chat.Calls.Should().ContainSingle();
		var user = chat.Calls[0].User;
		user.Should().Contain("Request sent:").And.Contain("\"request\":\"sent\"").And.Contain(Template);
		user.Should().Contain("[3] /good - Good page").And.Contain("the full text of the good page");
		s.Out.ToString().Should().Contain("Your title match misses /good.");
		File.ReadAllText(Path.Combine(s.Dir, "s.t.diagnosis.md")).Should().Contain("misses /good");
	}

	[Test]
	public async Task A_query_with_hundreds_of_relevant_documents_lists_only_the_best_ten_and_counts_the_rest()
	{
		using var s = new Scratch(queries: 1);
		var ratings = string.Join(", ", Enumerable.Range(1, 5).Select(i => $"/top{i}: 3").Concat(Enumerable.Range(1, 20).Select(i => $"/low{i}: 1")));
		File.WriteAllText(Path.Combine(s.Dir, "s.judgements.yaml"), $"name: s\nk: 3\nqueries:\n  - q: query 1\n    id: q1\n    ratings: {{{ratings}}}\n");
		var chat = new Chat("x");

		var code = await s.Cli((_, _) => new Weak([]), chat).DiagnoseAsync(
			"s.judgements.yaml",
			"t",
			null,
			null,
			5,
			null,
			null,
			null,
			null,
			false,
			1,
			CancellationToken.None
		);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var user = chat.Calls[0].User;
		for (var i = 1; i <= 5; i++)
			user.Should().Contain($"[3] /top{i}");
		user.Split('\n').Count(l => l.TrimStart().StartsWith("[1] /low", StringComparison.Ordinal)).Should().Be(FailureSelector.MaxMissing - 5);
		user.Should().Contain("... and 15 more relevant documents");
	}

	[Test]
	public async Task Diagnose_flags_documents_the_lookup_cannot_find_and_dry_run_sends_nothing()
	{
		using var s = new Scratch();
		var chat = new Chat("x");

		var dry = await s.Cli((_, _) => new Weak([]), chat).DiagnoseAsync(
			"s.judgements.yaml",
			"t",
			null,
			["q1"],
			5,
			null,
			null,
			null,
			null,
			true,
			1,
			CancellationToken.None
		);
		dry.Should().Be(ExitCode.Ok);
		chat.Calls.Should().BeEmpty();
		s.Out.ToString().Should().Contain("Nothing was sent");

		await s.Cli((_, _) => new Weak([]), chat).DiagnoseAsync(
			"s.judgements.yaml",
			"t",
			null,
			["q1"],
			5,
			null,
			null,
			null,
			null,
			false,
			1,
			CancellationToken.None
		);
		chat.Calls[0].User.Should().Contain("not found in the index").And.Contain("## Query q1").And.NotContain("## Query q2");
	}

	private sealed class Described(string? info, Exception? fails = null) : ISearchTarget, IIndexInfo
	{
		public string Name => "t";

		public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => Task.FromResult(Hits("/bad", "/other"));

		public Task<string?> DescribeIndexAsync(CancellationToken cancellationToken) =>
			fails is null ? Task.FromResult(info) : Task.FromException<string?>(fails);

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	private static Task<int> Diagnose(Scratch s, ISearchTarget target, IChatClient chat, bool noIndexInfo = false) =>
		s.Cli((_, _) => target, chat).DiagnoseAsync(
			"s.judgements.yaml",
			"t",
			null,
			["q1"],
			5,
			null,
			null,
			null,
			null,
			false,
			1,
			CancellationToken.None,
			noIndexInfo
		);

	[Test]
	public async Task Diagnose_sends_the_index_summary_unless_asked_not_to()
	{
		using var s = new Scratch();
		var chat = new Chat("x");

		(await Diagnose(s, new Described("Index i\n  fields:\n    title: text analyzer=english"), chat)).Should().Be(ExitCode.Ok, s.Err.ToString());
		(await Diagnose(s, new Described("Index i\n  fields:\n    title: text analyzer=english"), chat, true)).Should().Be(ExitCode.Ok);

		chat.Calls[0].User.Should().Contain("title: text analyzer=english");
		chat.Calls[1].User.Should().NotContain("analyzer=english");
		s.Err.ToString().Should().Contain("including the index mapping and settings");
	}

	[Test]
	public async Task A_cluster_that_refuses_the_mapping_read_costs_a_warning_not_the_run()
	{
		using var s = new Scratch();
		var chat = new Chat("still answers");

		var code = await Diagnose(s, new Described(null, new HttpRequestException("GET /i/_mapping returned 403: forbidden")), chat);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		chat.Calls.Should().ContainSingle();
		chat.Calls[0].User.Should().NotContain("Index mapping");
		s.Err.ToString().Should().Contain("warning: could not read the index mapping").And.Contain("403");
	}

	[Test]
	public async Task Suggest_sends_the_index_summary_too()
	{
		using var s = new Scratch();
		var chat = new Chat("""[{"name":"v","rationale":"r","template":{"query":{"match":{"body":"{{query}}"}},"size":"{{size}}"}}]""");

		await s.Cli(
			(_, _) => new Described("Index i\n    body: text analyzer=standard"),
			chat,
			(_, _, n, _) => new DelegateTarget(n, (_, _) => Task.FromResult(Hits("/good")))
		).SuggestAsync("s.judgements.yaml", "t", null, 1, 8, 0.25, null, null, null, null, false, 1, CancellationToken.None);

		chat.Calls[0].User.Should().Contain("body: text analyzer=standard");
	}

	[Test]
	public async Task Suggest_runs_the_variants_and_reports_train_and_holdout_separately()
	{
		using var s = new Scratch();
		var answer = """[{"name":"boost-title","rationale":"titles win","template":{"query":{"match":{"title":{"query":"{{query}}","boost":3}}}}}]""";
		var chat = new Chat(answer);
		string? receivedTemplate = null;

		ISearchTarget Variant(JudyConfig c, TargetConfig t, string name, string template)
		{
			receivedTemplate = template;
			return new DelegateTarget(name, (_, _) => Task.FromResult(Hits("/good", "/other")));
		}

		var code = await s.Cli((_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/bad", "/good", "/other"))), chat, Variant).SuggestAsync(
			"s.judgements.yaml",
			"t",
			null,
			3,
			8,
			0.25,
			null,
			null,
			null,
			null,
			false,
			1,
			CancellationToken.None,
			noJudge: true
		);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		receivedTemplate.Should().Contain("\"boost\": 3");
		var text = s.Out.ToString();
		text.Should().Contain("boost-title").And.Contain("better on both").And.Contain("holdout 2 queries");
		File.ReadAllText(Path.Combine(s.Dir, "s.t.boost-title.json")).Should().Contain("boost");
		// the model saw only training queries, never a holdout one
		var (_, held) = HoldoutSplit.Split(Enumerable.Range(1, 8).Select(i => $"q{i}"), 0.25);
		foreach (var h in held)
			chat.Calls[0].User.Should().NotContain($"## Query {h}:");
		// nothing in the configuration changed
		File.ReadAllText(Path.Combine(s.Dir, "q.json")).Should().Be(Template);
	}

	[Test]
	[Arguments("""[{"name":"a","rationale":"no template here"}]""")]
	[Arguments("I could not find a better request for these queries.")]
	public async Task Suggest_keeps_the_models_answer_when_none_of_it_can_be_run(string answer)
	{
		using var s = new Scratch();
		var chat = new Chat(answer);

		var code = await s.Cli(
			(_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/bad", "/good", "/other"))),
			chat,
			(_, _, n, _) => new DelegateTarget(n, (_, _) => Task.FromResult(Hits("/good")))
		).SuggestAsync("s.judgements.yaml", "t", null, 3, 8, 0.25, null, null, null, null, false, 1, CancellationToken.None);

		code.Should().NotBe(ExitCode.Ok);
		var file = Path.Combine(s.Dir, "s.t.answer.txt");
		File.ReadAllText(file).Should().Contain(answer.Trim());
		s.Err.ToString().Should().Contain("s.t.answer.txt");
	}

	[Test]
	public async Task Suggest_has_the_judge_label_the_pages_a_variant_finds_before_it_compares()
	{
		using var s = new Scratch();
		var chat = new Chat("""[{"name":"v","rationale":"r","template":{"query":{"match":{"title":"{{query}}"}},"size":"{{size}}"}}]""");
		var judgeChat = new EveryDocIsRight();

		// the baseline returns /bad first and the right page /good second; the variant returns the new page /new first, which nobody has judged
		JudyCli Cli() =>
			new(
				s.Out,
				s.Err,
				s.Dir,
				_ => null,
				(_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/bad", "/good", "/other"))),
				(_, _, _) => new LlmJudge(judgeChat),
				(_, _, _, _) => chat,
				(_, _, n, _) => new DelegateTarget(n, (_, _) => Task.FromResult(Hits("/new", "/good")))
			);

		var code = await Cli().SuggestAsync("s.judgements.yaml", "t", null, 1, 8, 0.25, null, null, null, null, false, 1, CancellationToken.None);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		judgeChat.Prompts.Should().NotBeEmpty();
		judgeChat.Prompts.Should().Contain(p => p.Contains("T /new"), "the page nobody had judged is sent to the judge");
		s.Out.ToString().Should().Contain("labelled").And.Contain("pages the variants returned that no one had judged");
		File.ReadAllText(Path.Combine(s.Dir, "s.llm.yaml")).Should().Contain("/new");
	}

	[Test]
	public async Task Suggest_with_no_judge_leaves_new_pages_unlabelled()
	{
		using var s = new Scratch();
		var chat = new Chat("""[{"name":"v","rationale":"r","template":{"query":{"match":{"title":"{{query}}"}},"size":"{{size}}"}}]""");
		var judgeChat = new EveryDocIsRight();
		var cli = new JudyCli(
			s.Out,
			s.Err,
			s.Dir,
			_ => null,
			(_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/bad", "/good", "/other"))),
			(_, _, _) => new LlmJudge(judgeChat),
			(_, _, _, _) => chat,
			(_, _, n, _) => new DelegateTarget(n, (_, _) => Task.FromResult(Hits("/new", "/good")))
		);

		await cli.SuggestAsync("s.judgements.yaml", "t", null, 1, 8, 0.25, null, null, null, null, false, 1, CancellationToken.None, noJudge: true);

		judgeChat.Prompts.Should().BeEmpty();
		s.Out.ToString().Should().NotContain("pages the variants returned that no one had judged");
	}

	[Test]
	public async Task Suggest_asks_once_more_when_the_first_answer_is_not_valid_json()
	{
		using var s = new Scratch();
		var chat = new Scripted(
			"""[{"name":"v","rationale":"r","template":""",
			"""[{"name":"v","rationale":"r","template":{"query":{"match":{"title":"{{query}}"}},"size":"{{size}}"}}]"""
		);

		var code = await s.Cli(
			(_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/bad", "/good", "/other"))),
			chat,
			(_, _, n, _) => new DelegateTarget(n, (_, _) => Task.FromResult(Hits("/good", "/other")))
		).SuggestAsync("s.judgements.yaml", "t", null, 1, 8, 0.25, null, null, null, null, false, 1, CancellationToken.None, noJudge: true);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		chat.Calls.Should().HaveCount(2);
		s.Err.ToString().Should().Contain("Asking once more");
		s.Out.ToString().Should().Contain("better on both");
	}

	[Test]
	public async Task Suggest_fails_with_the_answer_saved_when_the_second_answer_is_not_valid_either()
	{
		using var s = new Scratch();
		var chat = new Scripted("no json", "still no json");

		var code = await s.Cli(
			(_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/bad", "/good", "/other"))),
			chat,
			(_, _, n, _) => new DelegateTarget(n, (_, _) => Task.FromResult(Hits("/good")))
		).SuggestAsync("s.judgements.yaml", "t", null, 1, 8, 0.25, null, null, null, null, false, 1, CancellationToken.None, noJudge: true);

		code.Should().NotBe(ExitCode.Ok);
		chat.Calls.Should().HaveCount(2);
		File.ReadAllText(Path.Combine(s.Dir, "s.t.answer.txt")).Should().Contain("still no json");
	}

	[Test]
	public async Task Suggest_calls_a_gain_only_on_seen_queries_overfit()
	{
		using var s = new Scratch();
		var chat = new Chat("""[{"name":"v","rationale":"r","template":{"query":{"match":{"title":"{{query}}"}},"size":"{{size}}"}}]""");
		var (_, held) = HoldoutSplit.Split(Enumerable.Range(1, 8).Select(i => $"q{i}"), 0.25);
		// better for training queries, worse for the holdout ones
		ISearchTarget Variant(JudyConfig c, TargetConfig t, string name, string template) =>
			new DelegateTarget(name, (r, _) => Task.FromResult(held.Contains(r.QueryId!) ? Hits("/bad", "/other", "/good") : Hits("/good", "/other")));

		await s.Cli((_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/bad", "/good", "/other"))), chat, Variant).SuggestAsync(
			"s.judgements.yaml",
			"t",
			null,
			3,
			8,
			0.25,
			null,
			null,
			null,
			null,
			false,
			1,
			CancellationToken.None,
			noJudge: true
		);

		s.Out.ToString().Should().Contain("likely overfit");
	}

	[Test]
	public async Task Suggest_reports_a_variant_elasticsearch_rejects_and_refuses_other_target_kinds()
	{
		using var s = new Scratch();
		var chat = new Chat("""[{"name":"v","rationale":"r","template":{"query":{"match":{"title":{"query":"{{query}}","boost":2}}}}}]""");

		ISearchTarget Broken(JudyConfig c, TargetConfig t, string name, string template) =>
			new DelegateTarget(name, (_, _) => throw new HttpRequestException("400 parsing_exception"));

		var code = await s.Cli((_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/bad", "/good"))), chat, Broken).SuggestAsync(
			"s.judgements.yaml",
			"t",
			null,
			3,
			8,
			0.25,
			null,
			null,
			null,
			null,
			false,
			1,
			CancellationToken.None
		);
		code.Should().Be(ExitCode.Ok);
		s.Out.ToString().Should().Contain("failed:").And.Contain("parsing_exception");

		using var other = new Scratch("run");
		var refused = await other.Cli((_, _) => new DelegateTarget("r", (_, _) => Task.FromResult(Hits("/bad"))), chat).SuggestAsync(
			"s.judgements.yaml",
			"r",
			null,
			3,
			8,
			0.25,
			null,
			null,
			null,
			null,
			false,
			1,
			CancellationToken.None
		);
		refused.Should().Be(ExitCode.Usage);
		other.Err.ToString().Should().Contain("dsl, esql, tpuf and builder");
	}

	[Test]
	public async Task Suggest_dry_run_and_a_perfect_target_send_nothing()
	{
		using var s = new Scratch();
		var chat = new Chat("[]");

		await s.Cli((_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/good", "/other"))), chat).SuggestAsync(
			"s.judgements.yaml",
			"t",
			null,
			3,
			8,
			0.25,
			null,
			null,
			null,
			null,
			false,
			1,
			CancellationToken.None
		);
		s.Out.ToString().Should().Contain("nothing to improve");

		s.Out.GetStringBuilder().Clear();
		await s.Cli((_, _) => new DelegateTarget("t", (_, _) => Task.FromResult(Hits("/bad", "/good"))), chat).SuggestAsync(
			"s.judgements.yaml",
			"t",
			null,
			3,
			8,
			0.25,
			null,
			null,
			null,
			null,
			true,
			1,
			CancellationToken.None
		);
		s.Out.ToString().Should().Contain("Nothing was sent");
		chat.Calls.Should().BeEmpty();
	}
}
