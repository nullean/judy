using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Configuration;
using Nullean.Judy.Explain;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;
using Nullean.Judy.Turbopuffer;

namespace Nullean.Judy.Tests;

/// <summary>
/// The Turbopuffer target against a fake server. These pin the request judy sends and how it reads the answer; they do not
/// prove Turbopuffer accepts the request, which needs a live account (see validation/turbopuffer).
/// </summary>
public class TurbopufferTests
{
	private const string Key = "tpuf_s3cret";

	private sealed class Fake(Func<HttpRequestMessage, JsonNode?, (HttpStatusCode, string)> answer) : HttpMessageHandler
	{
		public List<(string Method, string Path, JsonNode? Body, string? Auth)> Calls { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var text = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			var body = text.Length == 0 ? null : JsonNode.Parse(text);
			Calls.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body, request.Headers.Authorization?.ToString()));
			var (status, reply) = answer(request, body);
			return new HttpResponseMessage(status) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
		}
	}

	private static TpufClient Client(Fake fake) => new("https://gcp-us-central1.turbopuffer.test", Key, handler: fake);

	private static readonly DocFields Fields = new("_id", "title", ["body"]);

	private const string Bm25 = """{"rank_by":["Sum",[["Product",3,["title","BM25","{{query}}"]],["body","BM25","{{query}}"]]]}""";

	private static TpufTarget Target(Fake fake, string template = Bm25, DocFields? fields = null) =>
		new("t", Client(fake), "docs", JsonNode.Parse(template)!, fields ?? Fields);

	private static string Rows(params string[] rows) => $$"""{"rows":[{{string.Join(",", rows)}}]}""";

	private static SearchRequest Request(string query = "red shoes", int size = 5) => new(query, size, new Dictionary<string, string>());

	// ---- search ----

	[Test]
	public async Task The_prefix_search_of_the_target_sends_last_as_prefix_on_every_bm25_clause_and_the_normal_search_does_not()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, Rows("""{"id":1,"$dist":1,"title":"Bulk"}""")));
		var target = Target(fake);

		var prefixSearch = (target as IPrefixSearch)?.PrefixSearch;
		await prefixSearch!(Request("bul"), CancellationToken.None);
		await target.SearchAsync(Request("bul"), CancellationToken.None);

		fake.Calls[0].Body!.ToJsonString().Should().Contain("\"last_as_prefix\":true");
		fake.Calls[0].Body!["rank_by"]![1]![1]![3]!["last_as_prefix"]!.GetValue<bool>().Should().BeTrue();
		fake.Calls[1].Body!.ToJsonString().Should().NotContain("last_as_prefix");
		(Target(fake, """{"rank_by":["v","ANN",[1]]}""") as IPrefixSearch)!.PrefixSearch.Should().BeNull();
	}

	[Test]
	public async Task Search_posts_the_rendered_body_with_a_bearer_key_and_reads_rows()
	{
		var fake = new Fake(
			(_, _) => (HttpStatusCode.OK, Rows("""{"id":7,"$dist":4.5,"title":"A","body":"alpha"}""", """{"id":"b-2","$dist":1.25,"title":"B"}"""))
		);

		var outcome = await Target(fake).SearchAsync(Request(), CancellationToken.None);

		var call = fake.Calls.Should().ContainSingle().Which;
		call.Method.Should().Be("POST");
		call.Path.Should().Be("/v2/namespaces/docs/query");
		call.Auth.Should().Be("Bearer " + Key);
		call.Body!["rank_by"]![1]![0]![2]![2]!.GetValue<string>().Should().Be("red shoes");
		call.Body["rank_by"]![1]![0]![1]!.GetValue<int>().Should().Be(3);
		call.Body["limit"]!.GetValue<int>().Should().Be(5);
		call.Body["include_attributes"]!.AsArray().Select(a => a!.GetValue<string>()).Should().Equal("title", "body");
		outcome.Hits.Select(h => h.Id).Should().Equal("7", "b-2");
		outcome.Hits[0].Score.Should().Be(4.5);
		outcome.Hits[0].Title.Should().Be("A");
		outcome.Hits[0].Text.Should().Be("alpha");
		outcome.Mode.Should().Be("lexical");
		outcome.RequestJson.Should().Contain("\"limit\":5");
	}

	[Test]
	public async Task A_query_with_quotes_and_brackets_cannot_change_the_shape_of_the_request()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, Rows()));

		await Target(fake).SearchAsync(Request("\"] , [\"x\", \"BM25\", \"y"), CancellationToken.None);

		var rank = fake.Calls[0].Body!["rank_by"]!;
		rank[1]!.AsArray().Count.Should().Be(2);
		rank[1]![1]![2]!.GetValue<string>().Should().Be("\"] , [\"x\", \"BM25\", \"y");
	}

	[Test]
	public async Task A_limit_and_attributes_the_template_sets_are_kept()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, Rows()));

		await Target(fake, """{"rank_by":["title","BM25","{{query}}"],"top_k":"{{size}}","include_attributes":["title","price"]}""").SearchAsync(
			Request(size: 9),
			CancellationToken.None
		);

		fake.Calls[0].Body!["top_k"]!.GetValue<int>().Should().Be(9);
		fake.Calls[0].Body!["limit"].Should().BeNull();
		fake.Calls[0].Body!["include_attributes"]!.AsArray().Count.Should().Be(2);
	}

	[Test]
	public async Task A_hit_is_found_by_the_id_the_docs_mapping_names()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, Rows("""{"id":1,"$dist":2,"url":"/a"}""")));

		var outcome = await Target(fake, Bm25, new DocFields("url", null, [])).SearchAsync(Request(), CancellationToken.None);

		outcome.Hits.Should().ContainSingle().Which.Id.Should().Be("/a");
		fake.Calls[0].Body!["include_attributes"]!.AsArray().Select(a => a!.GetValue<string>()).Should().Equal("url");
	}

	[Test]
	public async Task A_vector_request_is_semantic_and_a_mix_is_hybrid()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, Rows()));
		var semantic = """{"rank_by":["vector","ANN",["Embed","{{query}}",{"model":"m"}]]}""";
		var hybrid =
			"""{"queries":[{"rank_by":["vector","ANN",["Embed","{{query}}",{"model":"m"}]]},{"rank_by":["title","BM25","{{query}}"]}],"rerank_by":["RRF"]}""";

		(await Target(fake, semantic).SearchAsync(Request(), CancellationToken.None)).Mode.Should().Be("semantic");
		(await Target(fake, hybrid).SearchAsync(Request(), CancellationToken.None)).Mode.Should().Be("hybrid");
		fake.Calls[1].Body!["limit"].Should().BeNull("a multi-query request carries its limits in its queries");
	}

	[Test]
	public async Task One_result_list_is_read_as_it_is_and_several_are_fused_with_rrf()
	{
		string[] lists =
		[
			"""{"results":[{"rows":[{"id":1,"$dist":9},{"id":2,"$dist":8}]}]}""",
			"""{"results":[{"rows":[{"id":1,"$dist":0.1},{"id":2,"$dist":0.2},{"id":3,"$dist":0.3}]},{"rows":[{"id":3,"$dist":5},{"id":2,"$dist":4}]}]}""",
		];
		var template = """{"queries":[{"rank_by":["v","ANN",[1]]},{"rank_by":["t","BM25","{{query}}"]}]}""";

		var single = await Target(new Fake((_, _) => (HttpStatusCode.OK, lists[0])), template).SearchAsync(Request(), CancellationToken.None);
		var fused = await Target(new Fake((_, _) => (HttpStatusCode.OK, lists[1])), template).SearchAsync(Request(), CancellationToken.None);

		single.Hits.Select(h => h.Id).Should().Equal("1", "2");
		// 2 is in both lists (ranks 2 and 2), 3 is 3rd and 1st, 1 is only 1st: 3 = 1/63 + 1/61, 2 = 2/62, 1 = 1/61
		fused.Hits.Select(h => h.Id).Should().Equal("3", "2", "1");
		fused.Hits[0].Score.Should().BeApproximately(1.0 / 63 + 1.0 / 61, 1e-9);
	}

	[Test]
	public async Task The_size_caps_the_hits()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, Rows("""{"id":1}""", """{"id":2}""", """{"id":3}""")));

		var outcome = await Target(fake).SearchAsync(Request(size: 2), CancellationToken.None);

		outcome.Hits.Select(h => h.Id).Should().Equal("1", "2");
	}

	[Test]
	public async Task An_error_says_what_turbopuffer_said_and_never_the_key()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.BadRequest, """{"status":"error","error":"attribute title does not have full-text search"}"""));

		var act = () => Target(fake).SearchAsync(Request(), CancellationToken.None);

		var thrown = (await act.Should().ThrowAsync<HttpRequestException>()).Which;
		thrown.Message.Should().Contain("400").And.Contain("does not have full-text search").And.NotContain(Key);
	}

	// ---- lookup and index info ----

	private static (HttpStatusCode, string) Metadata(string idType) =>
		(HttpStatusCode.OK, $$$"""
			{"schema":{"id":{"type":"{{{idType}}}"},
			 "title":{"type":"string","full_text_search":{"stemming":true,"language":"english"}},
			 "body":{"type":"string","full_text_search":true},
			 "vector":{"type":"[3]f32","ann":true},"price":{"type":"float"}},
			 "approx_row_count":1200,"index":{"status":"up-to-date"}}
			""");

	[Test]
	[Arguments("uint", "number")]
	[Arguments("string", "string")]
	[Arguments("uuid", "string")]
	public async Task Lookup_filters_by_id_and_writes_each_id_as_the_type_the_schema_has(string idType, string written)
	{
		var fake = new Fake(
			(request, _) => request.RequestUri!.AbsolutePath.EndsWith("metadata", StringComparison.Ordinal)
				? Metadata(idType)
				: (HttpStatusCode.OK, Rows("""{"id":12,"title":"Twelve"}"""))
		);

		var hits = await ((IDocLookup)Target(fake)).LookupAsync(["12", "13"], CancellationToken.None);

		hits.Should().ContainSingle().Which.Id.Should().Be("12");
		var query = fake.Calls.Single(c => c.Path.EndsWith("/query", StringComparison.Ordinal)).Body!;
		query["filters"]![0]!.GetValue<string>().Should().Be("id");
		query["filters"]![1]!.GetValue<string>().Should().Be("In");
		query["filters"]![2]![0]!.GetValueKind().ToString().ToLowerInvariant().Should().Be(written);
		query["rank_by"]![0]!.GetValue<string>().Should().Be("id");
		query["limit"]!.GetValue<int>().Should().Be(2);
	}

	[Test]
	public async Task Lookup_of_no_ids_sends_nothing()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, Rows()));

		(await ((IDocLookup)Target(fake)).LookupAsync([], CancellationToken.None)).Should().BeEmpty();

		fake.Calls.Should().BeEmpty();
	}

	[Test]
	public async Task The_index_summary_names_the_searchable_attributes_with_their_settings()
	{
		var fake = new Fake((_, _) => Metadata("uint"));

		var text = await ((IIndexInfo)Target(fake)).DescribeIndexAsync(CancellationToken.None);

		fake.Calls[0].Method.Should().Be("GET");
		fake.Calls[0].Path.Should().Be("/v1/namespaces/docs/metadata");
		text.Should().Contain("about 1200 rows").And.Contain("title: string, full-text search (stemming=true, language=english)");
		text.Should().Contain("body: string, full-text search (defaults)").And.Contain("vector: [3]f32, ANN index").And.Contain("price: float");
		text.Should().NotContain("price: float, full-text");
	}

	// ---- rank_by ----

	[Test]
	public void The_clauses_of_a_weighted_sum_are_labelled_with_their_weight_and_made_unique()
	{
		var body = JsonNode.Parse("""{"rank_by":["Sum",[["Product",3,["title","BM25","x"]],["body","BM25","x"],["body","BM25","x"],["v","ANN",[1]]]]}""")!;

		var clauses = RankBy.Clauses(body);

		clauses.Select(c => c.Label).Should().Equal("title BM25 x3", "body BM25", "body BM25 #2");
		clauses[0].Expression.ToJsonString().Should().Be("""["Product",3,["title","BM25","x"]]""");
		RankBy.Total(body).Should().BeNull("a request with a vector clause has no BM25-only total");
		RankBy.Total(JsonNode.Parse(Bm25)!).Should().NotBeNull();
	}

	[Test]
	public void A_multi_query_request_prefixes_its_clauses_with_the_query()
	{
		var body = JsonNode.Parse("""{"queries":[{"rank_by":["a","BM25","x"]},{"rank_by":["b","BM25","x"]}]}""")!;

		RankBy.Clauses(body).Select(c => c.Label).Should().Equal("q1 a BM25", "q2 b BM25");
		RankBy.Total(body).Should().BeNull();
	}

	// ---- the breakdown ----

	private static Fake BreakdownServer(Func<HttpRequestMessage, JsonNode?, (HttpStatusCode, string)>? plan = null) =>
		new((request, body) =>
		{
			var path = request.RequestUri!.AbsolutePath;
			if (path.EndsWith("metadata", StringComparison.Ordinal))
				return Metadata("string");
			if (path.EndsWith("explain_query", StringComparison.Ordinal))
				return plan?.Invoke(request, body) ?? (HttpStatusCode.OK, """{"plan_text":"Project\n└─ Limit\n"}""");
			return body!["compute_attributes"] is null
				? (HttpStatusCode.OK, Rows("""{"id":"good"}"""))
				: (HttpStatusCode.OK, Rows("""{"id":"bad","c0":9.0,"c1":3.0,"total":12.0}""", """{"id":"good","c0":0.0,"c1":2.5,"total":2.5}"""));
		});

	[Test]
	public async Task The_breakdown_scores_each_bm25_clause_for_the_documents_asked_about_and_asks_for_the_plan()
	{
		var fake = BreakdownServer();
		var request = (await Target(fake).SearchAsync(Request(), CancellationToken.None)).RequestJson!;

		var breakdown = await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync(request, ["good", "bad"], CancellationToken.None);

		breakdown.Clauses.Should().Equal("title BM25 x3", "body BM25");
		breakdown.Docs[0].Should().Match<BreakdownDoc>(d => d.DocId == "good" && d.InIndex && d.PassesFilters && d.Total == 2.5);
		breakdown.Docs[0].Clauses.Should().Equal(0.0, 2.5);
		breakdown.Docs[1].Clauses.Should().Equal(9.0, 3.0);
		breakdown.Plan.Should().Contain("Limit");
		breakdown.Notes.Should().BeEmpty();
		var scoring = fake.Calls.Single(c => c.Body?["compute_attributes"] is not null).Body!;
		scoring["compute_attributes"]!["c0"]!.ToJsonString().Should().Be("""["Product",3,["title","BM25","red shoes"]]""");
		scoring["compute_attributes"]!["total"]!.ToJsonString().Should().Contain("Sum");
		scoring["filters"]!.ToJsonString().Should().Be("""["id","In",["good","bad"]]""");
		fake.Calls.Single(c => c.Path.EndsWith("explain_query", StringComparison.Ordinal)).Body!["rank_by"]![0]!.GetValue<string>().Should().Be("Sum");
	}

	[Test]
	public async Task The_breakdown_does_not_ask_for_the_id_attribute_because_turbopuffer_then_returns_the_key_twice()
	{
		// seen live: asking for include_attributes ["id"] returns {"id":7,"id":7,...}, and reading the row throws
		var fake = new Fake(
			(request, body) =>
				request.RequestUri!.AbsolutePath switch
				{
					var p when p.EndsWith("metadata", StringComparison.Ordinal) => Metadata("uint"),
					var p when p.EndsWith("explain_query", StringComparison.Ordinal) => (HttpStatusCode.OK, """{"plan_text":"p"}"""),
					_ =>
						body!["include_attributes"] is not null
							? (HttpStatusCode.OK, """{"rows":[{"id":7,"id":7,"c0":1.0,"total":1.0}]}""")
							: (HttpStatusCode.OK, """{"rows":[{"id":7,"c0":1.0,"total":1.0}]}"""),
				}
		);

		var breakdown = await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync("""{"rank_by":["title","BM25","x"]}""", ["7"], CancellationToken.None);

		breakdown.Docs[0].Should().Match<BreakdownDoc>(d => d.InIndex && d.Total == 1.0);
		fake.Calls.Single(c => c.Body?["compute_attributes"] is not null).Body!["include_attributes"].Should().BeNull();
	}

	[Test]
	public async Task A_document_that_is_missing_is_not_in_the_namespace_and_a_refused_plan_is_a_note()
	{
		var fake = BreakdownServer((_, _) => (HttpStatusCode.NotFound, """{"status":"error","error":"not found"}"""));
		var request = (await Target(fake).SearchAsync(Request(), CancellationToken.None)).RequestJson!;

		var breakdown = await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync(request, ["good", "ghost"], CancellationToken.None);

		breakdown.Docs[1].InIndex.Should().BeFalse();
		breakdown.Plan.Should().BeNull();
		breakdown.Notes.Should().ContainSingle().Which.Should().StartWith("explain_query gave no plan").And.Contain("404");
	}

	private const string FusedRequest =
		"""{"queries":[{"rank_by":["title","BM25","shoes"],"limit":3},{"rank_by":["emb","ANN",["Embed","shoes"]],"limit":2}],"rerank_by":["RRF",{"weights":[2,1],"rank_constant":10}],"limit":5}""";

	private static Fake FusedServer() =>
		new((request, body) =>
		{
			var path = request.RequestUri!.AbsolutePath;
			if (path.EndsWith("metadata", StringComparison.Ordinal))
				return Metadata("string");
			if (path.EndsWith("explain_query", StringComparison.Ordinal))
				return (HttpStatusCode.OK, $$"""{"plan_text":"plan of {{body!["rank_by"]![1]}}"}""");
			if (body!["rank_by"]![0]!.GetValue<string>() == "id")
				return (HttpStatusCode.OK, Rows("""{"id":"a"}""", """{"id":"c"}"""));
			return body["rank_by"]![1]!.GetValue<string>() == "BM25"
				? (HttpStatusCode.OK, Rows("""{"id":"a","$dist":5.0}""", """{"id":"b","$dist":4.0}""", """{"id":"c","$dist":3.0}"""))
				: (HttpStatusCode.OK, Rows("""{"id":"c","$dist":0.1}""", """{"id":"a","$dist":0.2}"""));
		});

	[Test]
	public async Task A_fused_request_is_scored_from_the_rank_of_each_document_in_each_query()
	{
		var fake = FusedServer();

		var breakdown = await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync(FusedRequest, ["a", "c", "z"], CancellationToken.None);

		breakdown.Clauses.Should().Equal("q1 title BM25 x2", "q2 emb ANN");
		// a is first in q1 and second in q2; c is third in q1 and first in q2; z is in neither list
		breakdown.Docs[0].Total.Should().BeApproximately(2.0 / 11 + 1.0 / 12, 1e-9);
		breakdown.Docs[1].Total.Should().BeApproximately(2.0 / 13 + 1.0 / 11, 1e-9);
		breakdown.Docs[1].Clauses[0].Should().BeApproximately(2.0 / 13, 1e-9);
		breakdown.Docs[2].Total.Should().Be(0.0);
		breakdown.Docs.Select(d => d.InIndex).Should().Equal(true, true, false);
		breakdown.Notes.Should().Contain(n => n.StartsWith("RRF fuses ranks", StringComparison.Ordinal) && n.Contains("(10 + rank)", StringComparison.Ordinal));
		breakdown.Notes.Should().Contain("a: q1 title BM25 x2 rank 1, q2 emb ANN rank 2");
		breakdown.Notes.Should().Contain("z: q1 title BM25 x2 not in its top 3, q2 emb ANN not in its top 2");
	}

	[Test]
	public async Task A_fused_request_runs_each_query_alone_at_its_own_depth_and_explains_each_one()
	{
		var fake = FusedServer();

		var breakdown = await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync(FusedRequest, ["a"], CancellationToken.None);

		var runs = fake.Calls.Where(c => c.Path.EndsWith("/query", StringComparison.Ordinal) && c.Body!["rank_by"]![0]!.GetValue<string>() != "id").ToList();
		runs.Select(r => r.Body!["limit"]!.GetValue<int>()).Should().Equal(3, 2);
		runs.Should().OnlyContain(r => r.Body!["queries"] == null && r.Body["rerank_by"] == null);
		breakdown.Plan.Should().Contain("q1 title BM25 x2:").And.Contain("q2 emb ANN:").And.Contain("plan of BM25").And.Contain("plan of ANN");
	}

	[Test]
	public async Task A_fused_request_does_not_ask_its_queries_for_attributes_because_the_id_would_come_back_twice()
	{
		var fake = FusedServer();
		var request = """{"queries":[{"rank_by":["title","BM25","x"],"limit":3,"include_attributes":["id","title"]}],"rerank_by":["RRF"]}""";

		await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync(request, ["a"], CancellationToken.None);

		fake.Calls.Where(c => c.Path.EndsWith("/query", StringComparison.Ordinal)).Should().OnlyContain(c => c.Body!["include_attributes"] == null);
	}

	[Test]
	public async Task A_fused_request_without_options_uses_equal_weights_and_the_default_rank_constant()
	{
		var fake = FusedServer();
		var request = """{"queries":[{"rank_by":["title","BM25","x"],"limit":3},{"rank_by":["emb","ANN",["Embed","x"]],"limit":2}],"rerank_by":["RRF"]}""";

		var breakdown = await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync(request, ["a"], CancellationToken.None);

		breakdown.Docs[0].Total.Should().BeApproximately(1.0 / 61 + 1.0 / 62, 1e-9);
		breakdown.Clauses.Should().Equal("q1 title BM25", "q2 emb ANN");
	}

	[Test]
	public async Task A_vector_request_shows_the_negative_distance_so_a_bigger_number_is_closer()
	{
		var fake = new Fake((request, body) =>
		{
			var path = request.RequestUri!.AbsolutePath;
			if (path.EndsWith("metadata", StringComparison.Ordinal))
				return Metadata("string");
			if (path.EndsWith("explain_query", StringComparison.Ordinal))
				return (HttpStatusCode.OK, """{"plan_text":"ann plan"}""");
			return (HttpStatusCode.OK, Rows("""{"id":"near","$dist":0.25}""", """{"id":"far","$dist":0.75}"""));
		});
		var request = """{"rank_by":["emb","ANN",["Embed","shoes"]],"limit":5}""";

		var breakdown = await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync(request, ["near", "far", "ghost"], CancellationToken.None);

		breakdown.Clauses.Should().Equal("emb ANN (-distance)");
		breakdown.Docs[0].Total.Should().Be(-0.25);
		breakdown.Docs[1].Clauses.Should().Equal(-0.75);
		breakdown.Docs[2].Should().Match<BreakdownDoc>(d => !d.InIndex && d.Total == null);
		breakdown.Plan.Should().Be("ann plan");
		breakdown.Notes.Should().Contain(n => n.Contains("negative of the distance", StringComparison.Ordinal));
		var scoring = fake.Calls.First(c => c.Path.EndsWith("/query", StringComparison.Ordinal)).Body!;
		scoring["rank_by"]!.ToJsonString().Should().Be("""["emb","ANN",["Embed","shoes"]]""");
		scoring["filters"]!.ToJsonString().Should().Be("""["id","In",["near","far","ghost"]]""");
	}

	[Test]
	public async Task A_document_the_filters_exclude_is_told_apart_from_one_that_scores_zero()
	{
		var fake = new Fake((request, body) =>
		{
			var path = request.RequestUri!.AbsolutePath;
			if (path.EndsWith("metadata", StringComparison.Ordinal))
				return Metadata("string");
			if (path.EndsWith("explain_query", StringComparison.Ordinal))
				return (HttpStatusCode.OK, """{"plan_text":"p"}""");
			return body!["compute_attributes"] is not null
				? (HttpStatusCode.OK, Rows("""{"id":"a","c0":1.0,"total":1.0}""", """{"id":"b","c0":0.0,"total":0.0}"""))
				: (HttpStatusCode.OK, Rows("""{"id":"a"}"""));
		});
		var request = """{"rank_by":["title","BM25","x"],"filters":["in_stock","Eq",true]}""";

		var breakdown = await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync(request, ["a", "b"], CancellationToken.None);

		breakdown.Docs.Select(d => d.PassesFilters).Should().Equal(true, false);
		var check = fake.Calls.Single(c => c.Body?["filters"]?[0]?.GetValue<string>() == "And").Body!;
		check["filters"]![1]![0]!.ToJsonString().Should().Be("""["in_stock","Eq",true]""");
	}

	[Test]
	public async Task A_request_of_several_vector_clauses_has_nothing_to_break_down_and_says_so()
	{
		var fake = BreakdownServer();

		var breakdown = await ((IDocScoreBreakdown)Target(fake)).BreakdownAsync(
			"""{"rank_by":["Sum",[["v","ANN",[1,2]],["w","ANN",[1,2]]]]}""",
			["a"],
			CancellationToken.None
		);

		breakdown.Clauses.Should().BeEmpty();
		breakdown.Notes.Should().Contain(n => n.Contains("no BM25 clause"));
		fake.Calls.Single(c => c.Path.EndsWith("/query", StringComparison.Ordinal)).Body!["compute_attributes"].Should().BeNull();
	}

	[Test]
	public void The_table_lists_the_clauses_that_differ_largest_gap_first_and_counts_the_rest()
	{
		var breakdown = new ScoreBreakdown(["a BM25", "b BM25", "c BM25"], [], null, []);
		var doc = new BreakdownDoc("good", true, true, 3.0, [1.0, 2.0, 0.0]);
		var against = new BreakdownDoc("bad", true, true, 8.5, [1.0, 7.5, 1.0]);

		var table = BreakdownFormatter.Table(breakdown, doc, against);

		var lines = table.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
		lines[1].Should().StartWith("b BM25").And.EndWith("+5.5");
		lines[2].Should().StartWith("c BM25").And.EndWith("+1");
		lines[3].Should().StartWith("total").And.EndWith("+5.5");
		lines[4].Should().Be("(1 clause score the two the same)");
	}

	// ---- init ----

	[Test]
	public void The_starter_weights_a_title_and_searches_the_text_attributes_and_writes_only_env_references()
	{
		var metadata = JsonNode.Parse(Metadata("uint").Item2)!;

		var start = TpufStarter.Propose(metadata, "docs", "live", "env:TURBOPUFFER_REGION", "env:TURBOPUFFER_API_KEY");

		var config = JudyConfig.Parse(start.ConfigYaml, ".");
		config.Connections["live"].Backend.Should().Be("turbopuffer");
		config.Connections["live"].Get("api_key").Should().Be("env:TURBOPUFFER_API_KEY");
		config.Targets["lexical"].Kind.Should().Be("tpuf");
		config.Targets["lexical"].Params["title_boost"].Should().Be("3");
		config.Docs.Title.Should().Be("title");
		var template = JsonNode.Parse(start.Templates["queries/lexical.json"])!;
		var rendered = JsonTemplate.Render(template, new SearchRequest("shoes", 10, config.Targets["lexical"].Params));
		rendered["rank_by"]!.ToJsonString().Should().Be("""["Sum",[["Product",3,["title","BM25","shoes"]],["body","BM25","shoes"]]]""");
		rendered["limit"]!.GetValue<int>().Should().Be(10);
		start.Notes.Should().Contain(n => n.Contains("vector has an ANN index"));
		start.ConfigYaml.Should().NotContain("tpuf_");
	}

	[Test]
	public void A_namespace_with_no_full_text_attribute_cannot_be_searched_and_init_says_so()
	{
		var metadata = JsonNode.Parse("""{"schema":{"id":"uint","price":"float"}}""")!;

		var act = () => TpufStarter.Propose(metadata, "docs", "live", "r", "k");

		act.Should().Throw<FormatException>().WithMessage("*no attribute with full-text search*price:float*");
	}

	// ---- configuration ----

	[Test]
	public void A_turbopuffer_connection_needs_a_region_or_a_url()
	{
		var act = () => JudyConfig.Parse("connections:\n  c: {backend: turbopuffer}\n", ".");
		var ok = JudyConfig.Parse("connections:\n  c: {backend: turbopuffer, region: gcp-us-central1}\n  d: {backend: turbopuffer, url: 'http://x'}\n", ".");

		act.Should().Throw<FormatException>().WithMessage("connections.c needs a region*");
		ok.Connections.Should().HaveCount(2);
	}

	[Test]
	public async Task A_tpuf_target_is_created_from_its_connection_and_never_reads_an_elasticsearch_one()
	{
		var dir = Directory.CreateTempSubdirectory().FullName;
		await File.WriteAllTextAsync(Path.Combine(dir, "q.json"), Bm25);
		var config = JudyConfig.Parse(
			"connections:\n  c: {backend: turbopuffer, region: gcp-us-central1, api_key: " + Key + "}\n  e: {backend: elasticsearch, url: 'http://es'}\n" +
				"targets:\n  t: {tpuf: {connection: c, namespace: docs, file: q.json}}\n  bad: {tpuf: {connection: e, namespace: docs, file: q.json}}\n",
			dir
		);

		await using var target = Factories.CreateTarget(config, config.Target("t"));
		var wrong = () => Factories.CreateTarget(config, config.Target("bad"));

		target.Should().BeOfType<TpufTarget>();
		wrong.Should().Throw<FormatException>().WithMessage("*is a elasticsearch connection, and this needs a turbopuffer one*");
	}

	[Test]
	public void A_missing_key_names_the_variable_and_not_a_value()
	{
		var config = JudyConfig.Parse("connections:\n  c: {backend: turbopuffer, region: r, api_key: 'env:JUDY_TEST_NO_SUCH_KEY'}\n", ".");

		var act = () => Factories.CreateTpufClient(config.Connections["c"], "connections.c");

		act.Should().Throw<FormatException>().WithMessage("*JUDY_TEST_NO_SUCH_KEY*not set*");
	}
}
