using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using CsCheck;
using Nullean.Judy.Advising;
using Nullean.Judy.Cli;
using Nullean.Judy.Configuration;
using Nullean.Judy.Elasticsearch;
using Nullean.Judy.Explain;
using Nullean.Judy.Judging;
using Nullean.Judy.Model;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;

namespace Nullean.Judy.Tests;

public class WhyTests
{
	// ---- fixtures: explain trees shaped like Elasticsearch 8 BM25 output ----

	private static JsonObject N(double value, string description, params JsonObject[] details) =>
		new() { ["value"] = value, ["description"] = description, ["details"] = new JsonArray([.. details.Select(d => (JsonNode?)d)]) };

	private static JsonObject Weight(string clause, double score) =>
		N(
			score,
			$"weight({clause} in 3) [PerFieldSimilarity], result of:",
			N(
				score,
				"score(freq=1.0), computed as boost * idf * tf from:",
				N(2.2, "boost"),
				N(
					1.8,
					"idf, computed as log(1 + (N - n + 0.5) / (n + 0.5)) from:",
					N(3, "n, number of documents containing term"),
					N(40, "N, total number of documents with field")
				),
				N(
					score / 3.96,
					"tf, computed as freq / (freq + k1 * (1 - b + b * dl / avgdl)) from:",
					N(1, "freq, occurrences of term within document"),
					N(1.2, "k1, term saturation parameter"),
					N(0.75, "b, length normalization parameter"),
					N(12, "dl, length of field"),
					N(30, "avgdl, average length of field")
				)
			)
		);

	/// <summary>A document that matches in the body only.</summary>
	private static JsonObject Body(double bodyScore) => N(bodyScore, "max of:", N(bodyScore, "sum of:", Weight("body:shoes", bodyScore)));

	/// <summary>A document that matches in the title, with a boost.</summary>
	private static JsonObject Title(double titleScore, double bodyScore) =>
		N(titleScore + bodyScore, "sum of:", Weight("title:shoes^2.0", titleScore), Weight("body:shoes", bodyScore));

	private static ExplainNode Tree(JsonObject o) => ExplainNode.Parse(o)!;

	private static JsonObject Response(JsonObject explanation, bool matched = true) =>
		new() { ["_index"] = "docs-000001", ["_id"] = "abc", ["matched"] = matched, ["explanation"] = explanation };

	// ---- parsing and printing ----

	[Test]
	public void An_explain_response_is_read_into_a_tree_of_values_and_descriptions()
	{
		const string json =
			"""
			{"_index":"docs","_id":"1","matched":true,"explanation":{"value":3.5,"description":"sum of:","details":[
			 {"value":3.5,"description":"weight(title:shoes in 0) [PerFieldSimilarity], result of:","details":[]}]}}
			""";

		var tree = ExplainNode.FromResponse(JsonNode.Parse(json));

		tree.Should().NotBeNull();
		tree.Value.Should().Be(3.5);
		tree.Details.Should().ContainSingle().Which.Description.Should().StartWith("weight(title:shoes");
		ExplainNode.Parse(JsonNode.Parse("""{"nothing":1}""")).Should().BeNull();
	}

	[Test]
	public void Values_print_with_four_decimals_and_the_tree_is_indented_two_spaces_a_level()
	{
		var text = ExplainFormatter.Format(Tree(Body(2)));

		var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
		lines[0].Should().Be("2.0000 - max of:");
		lines[1].Should().Be("  2.0000 - sum of:");
		lines[2].Should().StartWith("    2.0000 - weight(body:shoes in 3)");
		lines.Should().Contain("        2.2000 - boost");
	}

	[Test]
	public void The_default_view_shows_every_node_and_collapse_shows_a_term_score_as_its_parts()
	{
		var tree = Tree(Body(2));

		var collapsed = ExplainFormatter.Format(tree, collapse: true);
		var full = ExplainFormatter.Format(tree);

		collapsed.Should().Contain("parts: boost 2.2000, idf 1.8000, tf 0.5051");
		collapsed.Should().NotContain("avgdl");
		full.Should().Contain("avgdl, average length of field").And.Contain("N, total number of documents with field");
		full.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Length.Should().Be(tree.Count);
	}

	[Test]
	public void A_depth_limit_hides_the_deeper_nodes_and_says_how_many()
	{
		var tree = Tree(Body(2));

		var text = ExplainFormatter.Format(tree, 1);

		text.Should().Contain("2.0000 - sum of:").And.NotContain("weight(body:shoes");
		text.Should().Contain("nested nodes hidden");
		ExplainFormatter.Format(tree, 0).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(2);
	}

	private static Gen<ExplainNode> TreeGen(int depth) =>
		depth == 0
			? Gen.Double[0, 10].Select(v => new ExplainNode(v, "leaf", []))
			: Gen.Select(Gen.Double[0, 10], TreeGen(depth - 1).List[0, 3], (v, kids) => new ExplainNode(v, "sum of:", kids));

	[Test]
	public void Property_the_default_prints_every_node_and_a_depth_limit_never_prints_below_the_limit()
	{
		Gen
			.Int[0, 4]
			.SelectMany(TreeGen)
			.Sample(tree =>
			{
				var all = ExplainFormatter.Format(tree).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
				all.Length.Should().Be(tree.Count);
				all[0].Should().StartWith(ExplainNode.Number(tree.Value));
				foreach (var limit in new[] { 0, 1, 2 })
				{
					var lines = ExplainFormatter.Format(tree, limit).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
					// a node at the limit may carry one marker line one level deeper, and nothing is printed below that
					lines.Max(l => l.Length - l.TrimStart().Length).Should().BeLessThanOrEqualTo((limit + 1) * 2);
					lines.Count(l => !l.TrimStart().StartsWith("...", StringComparison.Ordinal)).Should().BeLessThanOrEqualTo(tree.Count);
				}
			});
	}

	// ---- the clause comparison ----

	[Test]
	public void The_comparison_names_the_clauses_that_give_the_other_document_its_lead()
	{
		var doc = Tree(Body(2));
		var against = Tree(Title(4, 3));

		var deltas = ClauseDiff.Compare(doc, against);

		deltas.Select(d => d.Clause).Should().Equal("title:shoes^2.0", "body:shoes");
		deltas[0].Doc.Should().BeNull();
		deltas[0].Against.Should().Be(4);
		deltas[0].Delta.Should().Be(4);
		deltas[1].Delta.Should().Be(1);
		var text = ClauseDiff.Format(deltas, "doc", "against", doc.Value, against.Value);
		text.Should().Contain("gap +5.0000").And.Contain("title:shoes^2.0");
	}

	[Test]
	public void A_max_of_node_counts_only_its_largest_branch_and_equal_documents_have_no_difference()
	{
		var tree = Tree(N(5, "max of:", Weight("title:a", 5), Weight("body:a", 2)));

		ClauseDiff.Contributions(tree).Should().ContainKey("title:a").And.NotContainKey("body:a");
		ClauseDiff.Compare(tree, tree).Should().BeEmpty();
		ClauseDiff.Format([], "doc", "against", 5, 5).Should().Contain("no clause scores the two documents differently");
	}

	[Test]
	public void A_zero_leaf_adds_nothing_and_a_function_boost_counts_as_a_clause()
	{
		var tree = Tree(N(6, "function score, product of:", N(2, "min of:", N(2, "field value function: log1p(doc['pop'].value)")), N(3, "no matching term")));

		var map = ClauseDiff.Contributions(tree);

		map.Keys.Should().Contain("field value function: log1p(doc['pop'].value)");
		map.Should().HaveCount(2);
	}

	// ---- which query _explain gets ----

	[Test]
	public void The_query_of_the_request_is_taken_and_what_explain_leaves_out_is_named()
	{
		var plain = ExplainRequest.From("""{"query":{"match":{"title":"x"}},"size":10}""");
		var withKnn = ExplainRequest.From("""{"query":{"match":{"title":"x"}},"knn":{"field":"v"},"rescore":{}}""");

		plain.Query!.ToJsonString().Should().Be("""{"match":{"title":"x"}}""");
		plain.Notes.Should().BeEmpty();
		withKnn.Notes.Should().HaveCount(2).And.Contain(n => n.Contains("knn", StringComparison.Ordinal));
	}

	[Test]
	public void A_request_with_only_a_retriever_uses_its_standard_query_and_one_with_only_knn_has_none()
	{
		var retriever = ExplainRequest.From("""{"retriever":{"rrf":{"retrievers":[{"knn":{"field":"v"}},{"standard":{"query":{"match":{"t":"x"}}}}]}}}""");
		var knnOnly = ExplainRequest.From("""{"knn":{"field":"v","query_vector":[1]}}""");

		retriever.Query!.ToJsonString().Should().Be("""{"match":{"t":"x"}}""");
		retriever.Notes.Should().Contain(n => n.Contains("standard retriever", StringComparison.Ordinal));
		knnOnly.Query.Should().BeNull();
		ExplainRequest.From(null).Query.Should().BeNull();
		ExplainRequest.From("not json").Query.Should().BeNull();
		ExplainRequest.IsThin("hybrid").Should().BeTrue();
		ExplainRequest.IsThin("lexical").Should().BeFalse();
	}

	// ---- which document, and where it ranks ----

	private static JudgedQuery Judged(params (string Id, int Grade)[] ratings) =>
		new() { Id = "q1", Q = "red shoes", Ratings = [.. ratings.Select(r => new KeyValuePair<string, int>(r.Id, r.Grade))] };

	private static IReadOnlyList<RankedHit> Ranked(IdNormalizer n, params string[] ids) => WhyPlan.Rank([.. ids.Select(i => new Hit(i, null, null, 1))], n, 10);

	[Test]
	public void The_default_document_is_the_best_graded_relevant_one_that_is_not_rank_1()
	{
		var n = IdNormalizer.None;
		var ranked = Ranked(n, "/a", "/b", "/c");
		var q = Judged(("/a", 3), ("/b", 2), ("/missing", 3), ("/c", 3), ("/zero", 0));

		// /a is rank 1; /c and /missing are both grade 3, and the returned one comes first
		WhyPlan.PickDoc(q, ranked, 1, n).Should().Be("/c");
		WhyPlan.PickDoc(Judged(("/a", 3)), ranked, 1, n).Should().BeNull();
		WhyPlan.PickDoc(Judged(("/zero", 0)), ranked, 1, n).Should().BeNull();
	}

	[Test]
	public void Ranks_use_normalised_ids_count_a_document_once_and_keep_the_raw_id()
	{
		var n = new IdNormalizer(["trailing-slash", "lowercase"]);
		var ranked = Ranked(n, "/Shoes/", "/shoes", "/Boots/");

		ranked.Select(r => (r.Rank, r.Id, r.RawId)).Should().Equal((1, "/shoes", "/Shoes/"), (2, "/boots", "/Boots/"));
		WhyPlan.Find(ranked, "/BOOTS", n)!.Rank.Should().Be(2);
		WhyPlan.GradeOf(Judged(("/Boots/", 2), ("/boots", 3)), "/boots", n).Should().Be(3);
		WhyPlan.GradeOf(Judged(("/a", 1)), "/b", n).Should().BeNull();
	}

	// ---- the Elasticsearch calls ----

	private sealed class Fake(Func<HttpRequestMessage, string, (HttpStatusCode, string)> answer) : HttpMessageHandler
	{
		public List<(string Path, string Body)> Calls { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			Calls.Add((request.RequestUri!.PathAndQuery, body));
			var (status, text) = answer(request, body);
			return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
		}
	}

	private static readonly DocFields Fields = new("url", "title", ["body"]);

	private static EsClient Client(Fake fake) => new("http://es.test:9200", null, null, null, handler: fake);

	private static JsonNode Match() => JsonNode.Parse("""{"match":{"title":"shoes"}}""")!;

	[Test]
	public async Task The_document_is_found_by_its_id_field_and_explained_by_its_es_id_in_the_concrete_index()
	{
		var fake = new Fake(
			(request, _) => request.RequestUri!.AbsolutePath.EndsWith("_search", StringComparison.Ordinal)
				? (HttpStatusCode.OK, """{"hits":{"hits":[{"_index":"docs-000007","_id":"Zx9/1"}]}}""")
				: (HttpStatusCode.OK, Response(Body(2)).ToJsonString())
		);

		var result = await EsExplain.ExplainAsync(Client(fake), "docs", Fields, Match(), "/good", CancellationToken.None);

		result.InIndex.Should().BeTrue();
		result.Matched.Should().BeTrue();
		result.EsId.Should().Be("Zx9/1");
		result.Index.Should().Be("docs-000007");
		var lookup = JsonNode.Parse(fake.Calls[0].Body)!;
		lookup["query"]!["term"]!["url"]!.GetValue<string>().Should().Be("/good");
		fake.Calls[0].Path.Should().Be("/docs/_search");
		fake.Calls[1].Path.Should().Be("/docs-000007/_explain/Zx9%2F1");
		JsonNode.Parse(fake.Calls[1].Body)!["query"]!.ToJsonString().Should().Be("""{"match":{"title":"shoes"}}""");
		ExplainNode.FromResponse(result.Response)!.Value.Should().Be(2);
	}

	[Test]
	public async Task A_missing_document_is_not_in_the_index_and_nothing_is_explained()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, """{"hits":{"hits":[]}}"""));

		var result = await EsExplain.ExplainAsync(Client(fake), "docs", Fields, Match(), "/gone", CancellationToken.None);

		result.InIndex.Should().BeFalse();
		result.Matched.Should().BeNull();
		fake.Calls.Should().ContainSingle();
	}

	[Test]
	public async Task A_document_the_query_does_not_match_is_reported_as_matched_false_and_a_shared_id_is_noted()
	{
		var fake = new Fake(
			(request, _) => request.RequestUri!.AbsolutePath.EndsWith("_search", StringComparison.Ordinal)
				? (HttpStatusCode.OK, """{"hits":{"hits":[{"_index":"d","_id":"1"},{"_index":"d","_id":"2"}]}}""")
				: (HttpStatusCode.OK, Response(N(0, "no matching term"), false).ToJsonString())
		);

		var result = await EsExplain.ExplainAsync(Client(fake), "docs", Fields, Match(), "/page", CancellationToken.None);

		result.Matched.Should().BeFalse();
		result.Detail.Should().Contain("2 documents have this id");
	}

	[Test]
	public async Task An_explain_call_the_cluster_refuses_is_a_note_not_a_crash()
	{
		var fake = new Fake(
			(request, _) => request.RequestUri!.AbsolutePath.EndsWith("_search", StringComparison.Ordinal)
				? (HttpStatusCode.OK, """{"hits":{"hits":[{"_index":"d","_id":"1"}]}}""")
				: (HttpStatusCode.BadRequest, """{"error":{"type":"parsing_exception","reason":"unknown query [knn]"}}""")
		);

		var result = await EsExplain.ExplainAsync(Client(fake), "docs", Fields, Match(), "/page", CancellationToken.None);

		result.InIndex.Should().BeTrue();
		result.Matched.Should().BeNull();
		result.Detail.Should().Contain("_explain failed").And.Contain("unknown query [knn]");
	}

	[Test]
	public async Task The_dsl_target_explains_in_its_own_index()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, """{"hits":{"hits":[]}}"""));
		await using var target = new DslTarget("t", Client(fake), "my-index", JsonNode.Parse("{}")!, Fields);

		await ((IDocExplain)target).ExplainAsync(Match(), "/x", CancellationToken.None);

		fake.Calls[0].Path.Should().Be("/my-index/_search");
	}

	// ---- the prompt ----

	[Test]
	public void The_prompt_carries_the_query_intent_request_both_trees_and_the_index_and_asks_for_a_hypothesis()
	{
		var context = new WhyContext(
			"red shoes",
			"wants running shoes",
			"""{"query":{"match":{"title":"red shoes"}}}""",
			"/good",
			3,
			"/good: matches the query",
			"2.0000 - max of:",
			"/bad",
			0,
			"/bad: ranked 1",
			"5.0000 - sum of:",
			"clause table",
			["the request also has knn"],
			"Index docs\n  fields:\n    title: text analyzer=english"
		);

		var prompt = WhyAdvisor.BuildPrompt(context);

		prompt.Should().Contain("Query: red shoes").And.Contain("Intent: wants running shoes").And.Contain("Request sent:");
		prompt.Should().Contain("/good (judged grade 3)").And.Contain("2.0000 - max of:").And.Contain("5.0000 - sum of:").And.Contain("clause table");
		prompt.Should().Contain("the request also has knn").And.Contain("analyzer=english");
		WhyAdvisor.SystemPrompt.Should().Contain("hypothesis").And.Contain("Say what you cannot see");
	}

	// ---- the command ----

	private sealed class Scratch : IDisposable
	{
		public string Dir { get; } = Directory.CreateTempSubdirectory("judy-why-").FullName;
		public StringWriter Out { get; } = new();
		public StringWriter Err { get; } = new();

		public Scratch(string kind = "dsl", string? docs = null)
		{
			File.WriteAllText(
				Path.Combine(Dir, "judy.yaml"),
				"clusters: {c: {url: \"http://es.test\", api_key: \"env:SECRET_KEY\"}}\n" + (docs is null ? "" : docs + "\n") + kind switch
				{
					"dsl" => "targets: {t: {dsl: {cluster: c, index: i, file: q.json}}}\n",
					"esql" => "targets: {t: {esql: {cluster: c, query: \"FROM i | LIMIT 1\"}}}\n",
					"http" => "targets: {t: {http: {url: \"http://svc.test/s\"}}}\n",
					_ => "targets: {t: {run: {file: x.run}}}\n"
				}
			);
			File.WriteAllText(Path.Combine(Dir, "q.json"), """{"query":{"match":{"title":"{{query}}"}}}""");
			File.WriteAllText(Path.Combine(Dir, "x.run"), "");
			File.WriteAllText(
				Path.Combine(Dir, "s.judgements.yaml"),
				"name: s\nk: 3\nqueries:\n  - q: red shoes\n    id: q1\n    intent: running shoes\n    ratings: {/good: 3, /ok: 2, /bad: 0, /gone: 1}\n"
			);
		}

		public JudyCli Cli(ISearchTarget target, IChatClient? chat = null) =>
			new(Out, Err, Dir, _ => null, (_, _) => target, null, (_, _, _, _) => chat ?? new Chat("unused"));

		public void Dispose() => Directory.Delete(Dir, true);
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

	/// <summary>A target that returns fixed hits and explains by raw id from a table.</summary>
	private sealed class Explaining(
		string[] hits,
		Dictionary<string, DocExplanation> table,
		string request = """{"query":{"match":{"title":"red shoes"}},"size":3}""",
		string? mode = null
	) : ISearchTarget, IDocExplain, IIndexInfo
	{
		public List<string> Asked { get; } = [];

		public string Name => "t";

		public Task<SearchOutcome> SearchAsync(SearchRequest request1, CancellationToken cancellationToken) =>
			Task.FromResult(new SearchOutcome([.. hits.Select((h, i) => new Hit(h, "T " + h, "text", 10 - i))], request, mode));

		public Task<DocExplanation> ExplainAsync(JsonNode query, string docId, CancellationToken cancellationToken)
		{
			Asked.Add(docId);
			return Task.FromResult(table.TryGetValue(docId, out var e) ? e : new DocExplanation(docId, false, null, null, null, null));
		}

		public Task<string?> DescribeIndexAsync(CancellationToken cancellationToken) =>
			Task.FromResult<string?>("Index i\n  fields:\n    title: text analyzer=english");

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}

	private static DocExplanation Found(string id, JsonObject tree, bool matched = true) => new(id, true, "i", "es-" + id, matched, Response(tree, matched));

	private static Dictionary<string, DocExplanation> Table() =>
		new() { ["/bad"] = Found("/bad", Title(4, 3)), ["/ok"] = Found("/ok", Body(2)), ["/good"] = Found("/good", Body(1.5)), };

	private static Task<int> Why(
		Scratch s,
		ISearchTarget target,
		string? doc = null,
		string? against = null,
		int? depth = null,
		bool collapse = false,
		bool llm = false,
		bool noIndexInfo = false,
		bool dryRun = false,
		IChatClient? chat = null
	) =>
		s.Cli(target, chat).WhyAsync(
			"s.judgements.yaml",
			"t",
			null,
			"q1",
			doc,
			against,
			depth,
			collapse,
			llm,
			noIndexInfo,
			null,
			null,
			null,
			dryRun,
			CancellationToken.None
		);

	[Test]
	public async Task The_default_document_is_compared_with_the_top_result_and_both_trees_and_the_clause_gap_print()
	{
		using var s = new Scratch();
		var target = new Explaining(["/bad", "/ok", "/x"], Table());

		var code = await Why(s, target);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var text = s.Out.ToString();
		// /good has the top grade and is not at rank 1, so it is the default
		text.Should().Contain("wanted:  /good: matches the query (explained score 1.5000) but is not in the top 3");
		text.Should().Contain("against: /bad: matches the query, ranked 1 of the top 3, score 10.0000");
		text.Should().Contain("Explanation for /good:").And.Contain("Explanation for /bad:");
		text.Should().Contain("title:shoes^2.0").And.Contain("gap +5.5000");
		target.Asked.Should().Equal("/good", "/bad");
	}

	[Test]
	public async Task A_named_document_that_is_ranked_reports_its_rank_and_score()
	{
		using var s = new Scratch();

		await Why(s, new Explaining(["/bad", "/ok", "/x"], Table()), doc: "/ok");

		s.Out.ToString().Should().Contain("wanted:  /ok: matches the query, ranked 2 of the top 3, score 9.0000");
	}

	[Test]
	public async Task Swapping_the_documents_is_visible_in_the_output_so_the_roles_cannot_be_mixed_up()
	{
		using var s = new Scratch();
		var target = new Explaining(["/bad", "/ok", "/x"], Table());

		await Why(s, target, doc: "/ok", against: "/bad");
		var forward = s.Out.ToString();

		forward
			.IndexOf("Explanation for /ok:", StringComparison.Ordinal)
			.Should()
			.BeLessThan(forward.IndexOf("Explanation for /bad:", StringComparison.Ordinal));
		forward.Should().Contain("gap +5.0000").And.NotContain("gap -");
	}

	[Test]
	public async Task A_document_that_is_already_the_top_result_is_said_to_be_so_and_nothing_is_explained()
	{
		using var s = new Scratch();
		var target = new Explaining(["/good", "/bad"], Table());

		var code = await Why(s, target, doc: "/good");

		code.Should().Be(ExitCode.Ok);
		s.Out.ToString().Should().Contain("/good is already the top result");
		target.Asked.Should().BeEmpty();
	}

	[Test]
	public async Task A_document_the_query_does_not_match_is_reported_as_not_matching_and_is_not_called_ranked()
	{
		using var s = new Scratch();
		var table = Table();
		table["/good"] = Found("/good", N(0, "no matching term"), matched: false);
		var target = new Explaining(["/bad", "/ok", "/x"], table);

		var code = await Why(s, target, doc: "/good");

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var text = s.Out.ToString();
		text.Should().Contain("/good: does not match the query");
		text.Should().NotContain("/good: matches").And.NotContain("/good: returned");
		text.Should().Contain("no matching term");
	}

	[Test]
	public async Task A_matching_document_outside_the_top_k_is_told_apart_from_one_that_does_not_match()
	{
		using var s = new Scratch();
		var target = new Explaining(["/bad", "/ok", "/x"], Table());

		await Why(s, target, doc: "/good");

		s.Out.ToString().Should().Contain("/good: matches the query (explained score 1.5000) but is not in the top 3");
	}

	[Test]
	public async Task A_document_that_is_not_in_the_index_is_said_so_and_the_other_side_still_prints()
	{
		using var s = new Scratch();
		var target = new Explaining(["/bad", "/ok", "/x"], Table());

		var code = await Why(s, target, doc: "/gone");

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var text = s.Out.ToString();
		text.Should().Contain("/gone: not in the index");
		text.Should().Contain("Explanation for /bad:").And.NotContain("Explanation for /gone:");
		text.Should().NotContain("Clauses that score");
	}

	[Test]
	public async Task The_es_id_lookup_uses_the_id_as_the_index_returned_it_not_the_normalised_one()
	{
		using var s = new Scratch(docs: "docs: {normalize: [trailing-slash, lowercase]}");
		var table = new Dictionary<string, DocExplanation> { ["/Bad/"] = Found("/Bad/", Title(4, 3)), ["/OK/"] = Found("/OK/", Body(2)), };
		var target = new Explaining(["/Bad/", "/OK/", "/x"], table);

		var code = await Why(s, target, doc: "/ok");

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		target.Asked.Should().Equal("/OK/", "/Bad/");
		s.Out.ToString().Should().Contain("/ok: matches the query, ranked 2");
	}

	[Test]
	public async Task Depth_and_collapse_shorten_the_tree_and_the_default_prints_all_of_it()
	{
		using var s1 = new Scratch();
		using var s2 = new Scratch();
		using var s3 = new Scratch();

		await Why(s1, new Explaining(["/bad", "/ok"], Table()), "/ok", depth: 0);
		await Why(s2, new Explaining(["/bad", "/ok"], Table()), "/ok", collapse: true);
		await Why(s3, new Explaining(["/bad", "/ok"], Table()), "/ok");

		s1.Out.ToString().Should().Contain("nested nodes hidden").And.NotContain("weight(body:shoes");
		s2.Out.ToString().Should().Contain("parts: boost").And.NotContain("avgdl");
		s3.Out.ToString().Should().Contain("avgdl, average length of field").And.NotContain("parts:").And.NotContain("nested nodes hidden");
	}

	[Test]
	public async Task Without_llm_nothing_is_sent_to_a_model()
	{
		using var s = new Scratch();
		var chat = new Chat("x");

		var code = await Why(s, new Explaining(["/bad", "/ok"], Table()), chat: chat);

		code.Should().Be(ExitCode.Ok);
		chat.Calls.Should().BeEmpty();
		File.Exists(Path.Combine(s.Dir, "s.t.why.md")).Should().BeFalse();
		s.Out.ToString().Should().Contain("next: add --llm");
	}

	[Test]
	public async Task With_llm_the_prompt_has_the_query_intent_request_and_both_trees_and_the_answer_is_written()
	{
		using var s = new Scratch();
		var chat = new Chat("The title^2 clause explains the gap.");

		var code = await Why(s, new Explaining(["/bad", "/ok"], Table()), "/ok", llm: true, chat: chat);

		code.Should().Be(ExitCode.Ok, s.Err.ToString());
		var user = chat.Calls.Should().ContainSingle().Subject.User;
		user.Should().Contain("Query: red shoes").And.Contain("Intent: running shoes").And.Contain("Request sent:");
		user.Should().Contain("/ok (judged grade 2)").And.Contain("/bad (judged grade 0)");
		user.Should().Contain("weight(body:shoes").And.Contain("weight(title:shoes^2.0").And.Contain("analyzer=english");
		user.Should().NotContain("SECRET_KEY").And.NotContain("es.test");
		File.ReadAllText(Path.Combine(s.Dir, "s.t.why.md")).Should().Contain("title^2 clause");
		s.Out.ToString().Should().Contain("hypothesis");
	}

	[Test]
	public async Task The_index_summary_stays_out_with_no_index_info_and_dry_run_sends_nothing()
	{
		using var s = new Scratch();
		var chat = new Chat("x");

		await Why(s, new Explaining(["/bad", "/ok"], Table()), llm: true, noIndexInfo: true, chat: chat);
		var dry = await Why(s, new Explaining(["/bad", "/ok"], Table()), llm: true, dryRun: true, chat: chat);

		chat.Calls.Should().ContainSingle();
		chat.Calls[0].User.Should().NotContain("analyzer=english");
		dry.Should().Be(ExitCode.Ok);
		s.Out.ToString().Should().Contain("Nothing was sent");
	}

	[Test]
	public async Task A_hybrid_request_prints_a_note_that_the_explanation_is_thin()
	{
		using var s = new Scratch();
		var request = """{"query":{"match":{"title":"red"}},"knn":{"field":"v","query_vector":[1]}}""";

		await Why(s, new Explaining(["/bad", "/ok"], Table(), request, "hybrid"));

		s.Out.ToString().Should().Contain("note: the request is hybrid").And.Contain("also has knn");
	}

	[Test]
	[Arguments("esql")]
	[Arguments("http")]
	[Arguments("run")]
	public async Task Targets_without_an_index_to_explain_exit_2_and_say_why(string kind)
	{
		using var s = new Scratch(kind);

		var code = await Why(s, new Explaining(["/bad"], Table()));

		code.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain($"judy why works on dsl and builder targets; t is {kind}");
	}

	[Test]
	public async Task An_unknown_query_a_set_with_no_candidate_and_a_request_without_a_query_exit_2()
	{
		using var s = new Scratch();
		var unknown = await s.Cli(new Explaining(["/bad"], Table())).WhyAsync(
			"s.judgements.yaml",
			"t",
			null,
			"nope",
			null,
			null,
			null,
			false,
			false,
			false,
			null,
			null,
			null,
			false,
			CancellationToken.None
		);
		var noCandidate = await Why(s, new Explaining(["/good"], Table()), doc: null);
		var knnOnly = await Why(s, new Explaining(["/bad"], Table(), """{"knn":{"field":"v","query_vector":[1]}}"""));

		unknown.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("not in the set: nope");
		noCandidate.Should().Be(ExitCode.Ok);
		knnOnly.Should().Be(ExitCode.Usage);
		s.Err.ToString().Should().Contain("needs a request with a query to explain");
	}

	[Test]
	public async Task A_search_that_fails_exits_3()
	{
		using var s = new Scratch();
		var target = new DelegateExplaining();

		var code = await Why(s, target);

		code.Should().Be(ExitCode.Io);
		s.Err.ToString().Should().Contain("cluster down");
	}

	private sealed class DelegateExplaining : ISearchTarget, IDocExplain
	{
		public string Name => "t";

		public Task<SearchOutcome> SearchAsync(SearchRequest request, CancellationToken cancellationToken) => throw new HttpRequestException("cluster down");

		public Task<DocExplanation> ExplainAsync(JsonNode query, string docId, CancellationToken cancellationToken) => throw new InvalidOperationException();

		public ValueTask DisposeAsync() => ValueTask.CompletedTask;
	}
}
