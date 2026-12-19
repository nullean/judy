using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Configuration;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;
using Nullean.Judy.Turbopuffer;

namespace Nullean.Judy.Tests;

/// <summary>The commands on a Turbopuffer target, against a fake server.</summary>
public class TurbopufferCliTests
{
	private sealed class Fake(Func<HttpRequestMessage, JsonNode?, (HttpStatusCode, string)> answer) : HttpMessageHandler
	{
		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var text = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			var (status, reply) = answer(request, text.Length == 0 ? null : JsonNode.Parse(text));
			return new HttpResponseMessage(status) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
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

	private sealed class Scratch : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-tpuf-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();

		public Scratch()
		{
			File.WriteAllText(
				Path.Combine(Dir, "judy.yaml"),
				"connections: {c: {backend: turbopuffer, region: r, api_key: 'tpuf_key'}}\n" +
					"targets: {t: {tpuf: {connection: c, namespace: docs, file: q.json}}}\ndocs: {id: _id, title: title, text: [body]}\n"
			);
			File.WriteAllText(Path.Combine(Dir, "q.json"), """{"rank_by":["Sum",[["Product",3,["title","BM25","{{query}}"]],["body","BM25","{{query}}"]]]}""");
			File.WriteAllText(
				Path.Combine(Dir, "s.judgements.yaml"),
				"name: s\nk: 3\nqueries:\n  - q: red shoes\n    id: q1\n    intent: running shoes\n    ratings: {good: 3, ok: 2, bad: 0}\n"
			);
		}

		public TpufTarget Target(Fake fake) =>
			new(
				"t",
				new TpufClient("https://r.turbopuffer.test", "tpuf_key", handler: fake),
				"docs",
				JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "q.json")))!,
				new Nullean.Judy.Targets.DocFields("_id", "title", ["body"])
			);

		public JudyCli Cli(ISearchTarget target, IChatClient? chat = null) =>
			new(Out, Err, Dir, _ => null, (_, _) => target, null, (_, _, _, _) => chat ?? new Chat("unused"));

		public void Dispose() => Directory.Delete(Dir, true);
	}

	private static Fake Server() =>
		new((request, body) =>
		{
			var path = request.RequestUri!.AbsolutePath;
			if (path.EndsWith("metadata", StringComparison.Ordinal))
				return (HttpStatusCode.OK, """{"schema":{"id":"string","title":{"type":"string","full_text_search":{"stemming":true}}},"approx_row_count":3}""");
			if (path.EndsWith("explain_query", StringComparison.Ordinal))
				return (HttpStatusCode.OK, """{"plan_text":"Project\n└─ Limit limit = 3"}""");
			return body!["compute_attributes"] is null
				? (HttpStatusCode.OK, """{"rows":[{"id":"bad","$dist":12,"title":"Bad"},{"id":"ok","$dist":4,"title":"Ok"},{"id":"x","$dist":1,"title":"X"}]}""")
				: (HttpStatusCode.OK, """{"rows":[{"id":"bad","c0":9.0,"c1":3.0,"total":12.0},{"id":"good","c0":0.0,"c1":2.5,"total":2.5}]}""");
		});

	private static Task<int> Why(Scratch s, ISearchTarget target, bool llm = false, bool dryRun = false, IChatClient? chat = null) =>
		s.Cli(target, chat).WhyAsync(
			"s.judgements.yaml",
			"t",
			null,
			"q1",
			null,
			null,
			null,
			false,
			llm,
			false,
			null,
			null,
			null,
			dryRun,
			CancellationToken.None
		);

	[Test]
	public async Task Why_prints_where_each_document_stands_the_clauses_that_differ_and_the_plan()
	{
		using var s = new Scratch();

		var code = await Why(s, s.Target(Server()));

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var text = s.Out.ToString();
		text.Should().Contain("query q1: red shoes (target t, lexical)");
		text.Should().Contain("wanted:  good: scores 2.5000 but is not in the top 3");
		text.Should().Contain("against: bad: ranked 1 of the top 3, score 12.0000");
		text.Should().Contain("title BM25 x3").And.Contain("+9").And.Contain("total");
		text.Should().Contain("Query plan").And.Contain("Limit limit = 3");
	}

	[Test]
	public async Task Why_on_a_hybrid_target_shows_each_query_as_a_clause_and_a_document_below_every_list_scores_zero()
	{
		using var s = new Scratch();
		var fake = new Fake((request, body) =>
		{
			var path = request.RequestUri!.AbsolutePath;
			if (path.EndsWith("metadata", StringComparison.Ordinal))
				return (HttpStatusCode.OK, """{"schema":{"id":"string"},"approx_row_count":3}""");
			if (path.EndsWith("explain_query", StringComparison.Ordinal))
				return (HttpStatusCode.OK, """{"plan_text":"plan"}""");
			if (body!["queries"] is not null)
				return (HttpStatusCode.OK, """{"results":[{"rows":[{"id":"bad","$dist":0.03},{"id":"ok","$dist":0.02}]}]}""");
			if (body["rank_by"]![0]!.GetValue<string>() == "id")
				return (HttpStatusCode.OK, """{"rows":[{"id":"good"}]}""");
			return body["rank_by"]![1]!.GetValue<string>() == "BM25"
				? (HttpStatusCode.OK, """{"rows":[{"id":"bad","$dist":9},{"id":"ok","$dist":4}]}""")
				: (HttpStatusCode.OK, """{"rows":[{"id":"bad","$dist":0.1},{"id":"ok","$dist":0.2}]}""");
		});
		var hybrid = new TpufTarget(
			"t",
			new TpufClient("https://r.turbopuffer.test", "tpuf_key", handler: fake),
			"docs",
			JsonNode.Parse(
				"""{"queries":[{"rank_by":["title","BM25","{{query}}"],"limit":"{{size}}"},{"rank_by":["emb","ANN",["Embed","{{query}}"]],"limit":"{{size}}"}],"rerank_by":["RRF"]}"""
			)!,
			new Nullean.Judy.Targets.DocFields("_id", "title", ["body"])
		);

		var code = await Why(s, hybrid);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var text = s.Out.ToString();
		text.Should().Contain("(target t, hybrid)");
		text.Should().Contain("good: scores zero in every clause");
		text.Should().Contain("q1 title BM25").And.Contain("q2 emb ANN");
		text.Should().Contain("RRF fuses ranks").And.Contain("bad: q1 title BM25 rank 1, q2 emb ANN rank 1");
	}

	[Test]
	public async Task Why_with_llm_sends_the_turbopuffer_prompt_with_the_table_and_the_plan_and_writes_the_answer()
	{
		using var s = new Scratch();
		var chat = new Chat("The title clause carries the gap.");

		var code = await Why(s, s.Target(Server()), llm: true, chat: chat);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var (system, user) = chat.Calls.Should().ContainSingle().Which;
		system.Should().Contain("Turbopuffer").And.NotContain("_explain");
		user.Should().Contain("title BM25 x3").And.Contain("Query plan from Turbopuffer (explain_query):").And.Contain("Limit limit = 3");
		user.Should().Contain("Turbopuffer namespace docs");
		s.Out.ToString().Should().Contain("The title clause carries the gap.");
		File.Exists(Path.Combine(s.Dir, "s.t.why.md")).Should().BeTrue();
	}

	[Test]
	public async Task Why_dry_run_sends_nothing_to_the_model()
	{
		using var s = new Scratch();
		var chat = new Chat("unused");

		var code = await Why(s, s.Target(Server()), llm: true, dryRun: true, chat: chat);

		code.Should().Be(ExitCode.Ok);
		chat.Calls.Should().BeEmpty();
		s.Out.ToString().Should().Contain("Nothing was sent.");
	}

	private static Task<int> Suggest(
		Scratch s,
		ISearchTarget target,
		Chat chat,
		Func<JudyConfig, TargetConfig, string, string, ISearchTarget>? variant = null
	) =>
		new JudyCli(s.Out, s.Err, s.Dir, _ => null, (_, _) => target, null, (_, _, _, _) => chat, variant).SuggestAsync(
			"s.judgements.yaml",
			"t",
			null,
			1,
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

	[Test]
	public async Task Suggest_sends_the_turbopuffer_prompt_and_runs_the_variant_as_a_tpuf_target()
	{
		using var s = new Scratch();
		var chat = new Chat(
			"""[{"name":"title-5","rationale":"titles win","template":{"rank_by":["Sum",[["Product",5,["title","BM25","{{query}}"]],["body","BM25","{{query}}"]]],"limit":"{{size}}"}}]"""
		);
		string? received = null;
		string? receivedKind = null;

		ISearchTarget Variant(JudyConfig c, TargetConfig t, string name, string template)
		{
			received = template;
			receivedKind = t.Kind;
			return s.Target(Server());
		}

		var code = await Suggest(s, s.Target(Server()), chat, Variant);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var (system, user) = chat.Calls.Should().ContainSingle().Which;
		system.Should().Contain("Turbopuffer query request").And.Contain("rank_by").And.NotContain("Elasticsearch");
		user.Should().Contain("Turbopuffer request template").And.Contain("\"Product\"").And.Contain("Turbopuffer namespace docs");
		receivedKind.Should().Be("tpuf");
		JsonNode.Parse(received!)!["rank_by"]![1]![0]![1]!.GetValue<int>().Should().Be(5);
		File.Exists(Path.Combine(s.Dir, "s.t.title-5.json")).Should().BeTrue();
	}

	[Test]
	public async Task Suggest_drops_a_tpuf_variant_that_has_no_rank_by_or_an_unusable_fusion()
	{
		using var s = new Scratch();
		var chat = new Chat(
			"""
			[{"name":"es-style","rationale":"r","template":{"query":{"match":{"title":"{{query}}"}}}},
			 {"name":"one-query","rationale":"r","template":{"queries":[{"rank_by":["title","BM25","{{query}}"]}],"rerank_by":["RRF"]}},
			 {"name":"no-query","rationale":"r","template":{"rank_by":["title","BM25","fixed text"]}}]
			"""
		);

		var code = await Suggest(s, s.Target(Server()), chat);

		code.Should().NotBe(ExitCode.Ok);
		var err = s.Err.ToString();
		err.Should().Contain("es-style: it has no rank_by expression or queries array");
		err.Should().Contain("one-query: queries needs at least two requests");
		err.Should().Contain("no-query: it never uses {{query}}");
	}

	[Test]
	public void The_tpuf_check_accepts_a_hybrid_request_and_an_order_by_free_bm25_request()
	{
		Nullean
			.Judy
			.Advising
			.Suggester
			.Check("tpuf", """{"queries":[{"rank_by":["a","BM25","{{query}}"]},{"rank_by":["v","ANN",["Embed","{{query}}"]]}],"rerank_by":["RRF"]}""")
			.Should()
			.BeNull();
		Nullean.Judy.Advising.Suggester.Check("tpuf", """{"rank_by":["a","BM25","{{query}}"],"limit":"{{size}}"}""").Should().BeNull();
		Nullean.Judy.Advising.Suggester.Check("dsl", """{"rank_by":["a","BM25","{{query}}"]}""").Should().Be("it has no query or retriever");
	}

	[Test]
	public async Task Init_for_turbopuffer_writes_a_config_that_loads_from_a_saved_metadata_response()
	{
		using var s = new Scratch();
		File.WriteAllText(
			Path.Combine(s.Dir, "metadata.json"),
			"""{"schema":{"id":"uint","title":{"type":"string","full_text_search":true},"description":{"type":"string","full_text_search":true}}}"""
		);

		var code = await s.Cli(s.Target(Server())).InitAsync(
			"products",
			null,
			null,
			"live",
			"metadata.json",
			"fresh",
			false,
			CancellationToken.None,
			backend: "turbopuffer"
		);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var config = JudyConfig.Load(Path.Combine(s.Dir, "fresh", "judy.yaml"));
		config.Connections["live"].Backend.Should().Be("turbopuffer");
		config.Targets["lexical"].Kind.Should().Be("tpuf");
		config.Targets["lexical"].Settings["namespace"].Should().NotBeNull();
		File.ReadAllText(Path.Combine(s.Dir, "fresh", "queries", "lexical.json")).Should().Contain("BM25");
		s.Out.ToString().Should().Contain("The region and key are written as env: references");
	}

	private const string EmbeddedMetadata =
		"""{"schema":{"id":"uint","title":{"type":"string","full_text_search":true},"description":{"type":"string","full_text_search":true},"semantic":{"type":"string","filterable":false,"embed":{"attribute":"embed_semantic","model":"m"}},"embed_semantic":{"type":"[4096]f16","ann":{"distance_metric":"cosine_distance"}}}}""";

	[Test]
	public void Init_proposes_a_semantic_and_a_hybrid_target_when_turbopuffer_embeds_an_attribute()
	{
		var start = TpufStarter.Propose(JsonNode.Parse(EmbeddedMetadata)!, "docs", "live", "env:R", "env:K");

		var config = JudyConfig.Parse(start.ConfigYaml, ".");
		config.Targets.Keys.Should().BeEquivalentTo("lexical", "semantic", "hybrid");
		config.Targets["hybrid"].Params.Should().ContainKey("title_boost");
		var request = new SearchRequest("red shoes", 5, new Dictionary<string, string> { ["title_boost"] = "3" });
		var semantic = Nullean.Judy.Targets.JsonTemplate.Render(JsonNode.Parse(start.Templates["queries/semantic.json"])!, request);
		var hybrid = Nullean.Judy.Targets.JsonTemplate.Render(JsonNode.Parse(start.Templates["queries/hybrid.json"])!, request);
		semantic["rank_by"]!.ToJsonString().Should().Be("""["semantic","ANN",["Embed","red shoes"]]""");
		hybrid["rerank_by"]!.ToJsonString().Should().Be("""["RRF"]""");
		hybrid["queries"]![0]!["limit"]!.GetValue<int>().Should().Be(5);
		hybrid["queries"]![0]!["rank_by"]![1]![0]![1]!.GetValue<long>().Should().Be(3);
		RankBy.Mode(hybrid).Should().Be("hybrid");
		start.Notes.Should().Contain(n => n.Contains("semantic is embedded by Turbopuffer"));
	}

	[Test]
	public void Init_writes_no_semantic_target_for_a_vector_attribute_turbopuffer_does_not_embed()
	{
		var metadata = """{"schema":{"title":{"type":"string","full_text_search":true},"vec":{"type":"[8]f32","ann":{"distance_metric":"cosine_distance"}}}}""";

		var start = TpufStarter.Propose(JsonNode.Parse(metadata)!, "docs", "live", "env:R", "env:K");

		JudyConfig.Parse(start.ConfigYaml, ".").Targets.Keys.Should().BeEquivalentTo("lexical");
		start.Templates.Keys.Should().BeEquivalentTo("queries/lexical.json");
		start.Notes.Should().Contain(n => n.Contains("vec has an ANN index, but Turbopuffer does not embed"));
	}

	private static Fake RecallServer(string metadata, string reply, List<(string Path, JsonNode? Body)> calls) =>
		new((request, body) =>
		{
			calls.Add((request.RequestUri!.AbsolutePath, body));
			return request.RequestUri.AbsolutePath.EndsWith("metadata", StringComparison.Ordinal) ? (HttpStatusCode.OK, metadata) : (HttpStatusCode.OK, reply);
		});

	[Test]
	public async Task Recall_asks_turbopuffer_for_the_sampled_recall_and_reports_it()
	{
		using var s = new Scratch();
		List<(string Path, JsonNode? Body)> calls = [];
		var fake = RecallServer(EmbeddedMetadata, """{"avg_recall":0.97,"avg_exhaustive_count":10.0,"avg_ann_count":9.8}""", calls);

		var code = await s.Cli(s.Target(fake)).RecallAsync("t", null, 12, 7, CancellationToken.None);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var call = calls.Single(c => c.Path.EndsWith("_debug/recall", StringComparison.Ordinal));
		call.Path.Should().Be("/v1/namespaces/docs/_debug/recall");
		call.Body!["num"]!.GetValue<int>().Should().Be(12);
		call.Body["top_k"]!.GetValue<int>().Should().Be(7);
		s.Out.ToString().Should().Contain("recall@7 0.970").And.Contain("9.8 of the exact 10").And.Contain("comes from the vectors or the model");
	}

	[Test]
	public async Task Recall_below_a_threshold_says_the_index_loses_results()
	{
		using var s = new Scratch();
		var fake = RecallServer(EmbeddedMetadata, """{"avg_recall":0.6,"avg_exhaustive_count":10.0,"avg_ann_count":6.0}""", []);

		await s.Cli(s.Target(fake)).RecallAsync("t", null, 5, 10, CancellationToken.None);

		s.Out.ToString().Should().Contain("misses part of what exact search finds");
	}

	[Test]
	public async Task Recall_on_a_namespace_without_vectors_refuses_instead_of_reporting_zero()
	{
		using var s = new Scratch();
		List<(string Path, JsonNode? Body)> calls = [];
		var fake = RecallServer(
			"""{"schema":{"title":{"type":"string","full_text_search":true}}}""",
			"""{"avg_recall":0.0,"avg_exhaustive_count":10.0,"avg_ann_count":0.0}""",
			calls
		);

		var code = await s.Cli(s.Target(fake)).RecallAsync("t", null, 5, 10, CancellationToken.None);

		code.Should().NotBe(ExitCode.Ok);
		s.Err.ToString().Should().Contain("has no attribute with an ANN index");
		calls.Should().NotContain(c => c.Path.EndsWith("_debug/recall", StringComparison.Ordinal));
	}

	[Test]
	public async Task Recall_refuses_a_target_that_has_no_vector_search_to_measure()
	{
		using var s = new Scratch();
		var plain = new DelegateTarget("t", (_, _) => Task.FromResult(new SearchOutcome([], "{}", "lexical")));

		var code = await s.Cli(plain).RecallAsync("t", null, 5, 10, CancellationToken.None);

		code.Should().NotBe(ExitCode.Ok);
		s.Err.ToString().Should().Contain("recall measures approximate vector search");
	}

	[Test]
	public async Task Init_refuses_a_backend_it_does_not_know()
	{
		using var s = new Scratch();

		var code = await s.Cli(s.Target(Server())).InitAsync("p", null, null, "live", null, "x", false, CancellationToken.None, backend: "solr");

		code.Should().NotBe(ExitCode.Ok);
		s.Err.ToString().Should().Contain("--backend 'solr' is not known; use one of elasticsearch, turbopuffer.");
	}
}
