using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Configuration;
using Nullean.Judy.Import;
using Nullean.Judy.Targets;
using Nullean.Judy.Turbopuffer;

namespace Nullean.Judy.Tests;

/// <summary>Loading WANDS into Turbopuffer, against a fake server. These do not prove Turbopuffer accepts the writes; validation/turbopuffer does.</summary>
public class TurbopufferLoadTests
{
	private const string Products = "product_id\tproduct_name\tproduct_class\tcategory hierarchy\tproduct_description\tproduct_features\trating_count\taverage_rating\treview_count\n" +
		"7\tchair\tChairs\t\ta comfy chair\t\t1\t2\t3\n" + "12\ttable\t\tFurniture / Tables\t\tround:yes\t1\t2\t3\n";

	private sealed class Fake(Func<HttpRequestMessage, JsonNode?, (HttpStatusCode, string)> answer) : HttpMessageHandler
	{
		public List<(string Method, string Path, JsonNode? Body)> Calls { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var text = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			var body = text.Length == 0 ? null : JsonNode.Parse(text);
			Calls.Add((request.Method.Method, request.RequestUri!.AbsolutePath, body));
			var (status, reply) = answer(request, body);
			return new HttpResponseMessage(status) { Content = new StringContent(reply, Encoding.UTF8, "application/json") };
		}
	}

	private static TpufClient Client(Fake fake) => new("https://r.turbopuffer.test", "k", handler: fake);

	/// <summary>A namespace that does not exist until the first write, then reports its index as built.</summary>
	private static Fake Server(bool exists = false, string indexStatus = "up-to-date", string writeReply = """{"status":"OK","rows_affected":2}""")
	{
		var created = exists;
		return new Fake((request, _) =>
		{
			if (request.Method == HttpMethod.Get)
				return created
					? (HttpStatusCode.OK, "{\"schema\":{},\"index\":{\"status\":\"" + indexStatus + "\"}}")
					: (HttpStatusCode.NotFound, """{"status":"error","error":"namespace not found"}""");
			if (request.Method == HttpMethod.Delete)
			{
				created = false;
				return (HttpStatusCode.OK, """{"status":"OK"}""");
			}

			created = true;
			return (HttpStatusCode.OK, writeReply);
		});
	}

	[Test]
	public void Products_become_rows_with_a_numeric_id_and_only_the_text_that_is_there()
	{
		var rows = Wands.ToRows(Products).ToList();

		rows.Should().HaveCount(2);
		rows[0].ToJsonString().Should().Be("""{"id":7,"product_name":"chair","product_class":"Chairs","product_description":"a comfy chair"}""");
		rows[1]["id"]!.GetValue<long>().Should().Be(12);
		rows[1]["category_hierarchy"]!.GetValue<string>().Should().Be("Furniture / Tables");
		rows[1]["product_class"].Should().BeNull("an empty field is left out");
	}

	[Test]
	public void A_product_id_that_is_not_a_whole_number_is_reported_with_its_line()
	{
		var act = () => Wands.ToRows("product_id\tn\tc\th\td\tf\tr\ta\tv\nabc\tx\t\t\t\t\t1\t2\t3\n").ToList();

		act.Should().Throw<FormatException>().WithMessage("*abc*not a whole number*");
	}

	[Test]
	public async Task The_load_creates_the_namespace_in_batches_with_the_schema_on_the_first_write_only()
	{
		var fake = Server();
		var rows = Enumerable.Range(1, 5).Select(i => new JsonObject { ["id"] = i, ["product_name"] = "p" + i });

		var (loaded, indexed, _) = await TpufLoader.LoadAsync(
			Client(fake),
			"wands",
			TpufLoader.WandsSchema(),
			rows,
			false,
			2,
			null,
			TimeSpan.Zero,
			CancellationToken.None
		);

		loaded.Should().Be(5);
		indexed.Should().BeTrue();
		var writes = fake.Calls.Where(c => c.Method == "POST").ToList();
		writes.Select(w => w.Body!["upsert_rows"]!.AsArray().Count).Should().Equal(2, 2, 1);
		writes.Should().OnlyContain(w => w.Path == "/v2/namespaces/wands");
		writes[0].Body!["schema"]!["product_name"]!["full_text_search"]!.GetValue<bool>().Should().BeTrue();
		writes[1].Body!["schema"].Should().BeNull();
		fake.Calls.Should().NotContain(c => c.Method == "DELETE");
	}

	[Test]
	public async Task An_existing_namespace_is_an_error_and_is_never_deleted_without_recreate()
	{
		var fake = Server(exists: true);

		var act =
			() => TpufLoader.LoadAsync(Client(fake), "wands", null, [new JsonObject { ["id"] = 1 }], false, 10, null, TimeSpan.Zero, CancellationToken.None);

		(await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("already exists").And.Contain("--recreate");
		fake.Calls.Should().NotContain(c => c.Method == "DELETE" || c.Method == "POST");
	}

	[Test]
	public async Task Recreate_deletes_the_namespace_before_the_first_write()
	{
		var fake = Server(exists: true);

		await TpufLoader.LoadAsync(Client(fake), "wands", null, [new JsonObject { ["id"] = 1 }], true, 10, null, TimeSpan.Zero, CancellationToken.None);

		fake.Calls.Select(c => c.Method).Should().ContainInOrder("GET", "DELETE", "POST");
		fake.Calls.Single(c => c.Method == "DELETE").Path.Should().Be("/v2/namespaces/wands");
	}

	[Test]
	public async Task A_namespace_still_indexing_when_the_wait_ends_is_reported_not_failed()
	{
		var fake = Server(indexStatus: "updating");

		var (loaded, indexed, _) = await TpufLoader.LoadAsync(
			Client(fake),
			"wands",
			null,
			[new JsonObject { ["id"] = 1 }],
			false,
			10,
			null,
			TimeSpan.Zero,
			CancellationToken.None
		);

		loaded.Should().Be(1);
		indexed.Should().BeFalse();
	}

	[Test]
	public async Task A_write_turbopuffer_refuses_stops_the_load_with_its_reason()
	{
		var fake = new Fake(
			(request, _) => request.Method == HttpMethod.Get
				? (HttpStatusCode.NotFound, "{}")
				: (HttpStatusCode.BadRequest, """{"status":"error","error":"duplicate id in request"}""")
		);

		var act =
			() => TpufLoader.LoadAsync(Client(fake), "wands", null, [new JsonObject { ["id"] = 1 }], false, 10, null, TimeSpan.Zero, CancellationToken.None);

		(await act.Should().ThrowAsync<HttpRequestException>()).Which.Message.Should().Contain("duplicate id in request");
	}

	[Test]
	public void The_starter_files_are_a_config_judy_loads_and_a_request_that_renders()
	{
		var files = Wands.TurbopufferStarterFiles("judy-wands").ToDictionary(f => f.Path, f => f.Content);

		var config = JudyConfig.Parse(files["judy.yaml"], ".");

		config.Connections["live"].Backend.Should().Be("turbopuffer");
		config.Targets["lexical"].Kind.Should().Be("tpuf");
		config.Targets["lexical"].Settings["namespace"].Should().NotBeNull();
		config.Docs.Id.Should().Be("_id");
		var rendered = JsonTemplate.Render(
			JsonNode.Parse(files["queries/lexical.json"])!,
			new Nullean.Judy.Running.SearchRequest("salon chair", 10, new Dictionary<string, string>())
		);
		rendered["rank_by"]![1]![0]!.ToJsonString().Should().Be("""["Product",3,["product_name","BM25","salon chair"]]""");
		rendered["limit"]!.GetValue<int>().Should().Be(10);
		files["judy.yaml"].Should().NotContain("tpuf_");
	}

	[Test]
	public void An_embedded_namespace_gets_a_semantic_attribute_in_the_rows_and_the_schema()
	{
		var rows = Wands.ToRows(Products, semantic: true).ToList();
		var schema = TpufLoader.WandsSchema("nvidia/nemotron-3-embed-8b");

		rows[0]["product_semantic"]!.GetValue<string>().Should().Be("chair. Chairs. a comfy chair");
		rows[1]["product_semantic"]!.GetValue<string>().Should().Be("table");
		schema["product_semantic"]!["embed"]!.GetValue<string>().Should().Be("nvidia/nemotron-3-embed-8b");
		schema["product_semantic"]!["filterable"]!.GetValue<bool>().Should().BeFalse("long descriptions exceed the 4096 byte limit on a filterable string");
		TpufLoader.WandsSchema().ContainsKey("product_semantic").Should().BeFalse();
		Wands.ToRows(Products).First().ContainsKey("product_semantic").Should().BeFalse();
	}

	[Test]
	public async Task The_embedding_tokens_of_every_write_are_added_up_and_a_write_that_reports_none_adds_nothing()
	{
		var embedded = await TpufLoader.LoadAsync(
			Client(Server(writeReply: """{"status":"OK","performance":{"embedding_tokens":12}}""")),
			"w",
			null,
			Enumerable.Range(1, 5).Select(i => new JsonObject { ["id"] = i }),
			false,
			2,
			null,
			TimeSpan.Zero,
			CancellationToken.None
		);
		var plain = await TpufLoader.LoadAsync(
			Client(Server()),
			"w",
			null,
			[new JsonObject { ["id"] = 1 }],
			false,
			2,
			null,
			TimeSpan.Zero,
			CancellationToken.None
		);

		embedded.EmbeddingTokens.Should().Be(36, "three writes of 12 tokens each");
		plain.EmbeddingTokens.Should().Be(0);
	}

	[Test]
	public async Task The_distance_metric_goes_with_the_schema_on_the_first_write_only()
	{
		var fake = Server();
		var rows = Enumerable.Range(1, 3).Select(i => new JsonObject { ["id"] = i });

		await TpufLoader.LoadAsync(
			Client(fake),
			"w",
			TpufLoader.WandsSchema("m"),
			rows,
			false,
			2,
			null,
			TimeSpan.Zero,
			CancellationToken.None,
			TpufLoader.DistanceMetric
		);

		var writes = fake.Calls.Where(c => c.Method == "POST").ToList();
		writes[0].Body!["distance_metric"]!.GetValue<string>().Should().Be("cosine_distance");
		writes[1].Body!["distance_metric"].Should().BeNull();
	}

	[Test]
	public async Task A_rate_limited_write_is_retried_and_a_bad_request_is_not()
	{
		var attempts = 0;
		var limited = new Fake((request, _) =>
		{
			if (request.Method == HttpMethod.Get)
				return attempts == 0 ? (HttpStatusCode.NotFound, "{}") : (HttpStatusCode.OK, """{"index":{"status":"up-to-date"}}""");
			attempts++;
			return attempts < 3 ? ((HttpStatusCode)429, """{"status":"error","error":"slow down"}""") : (HttpStatusCode.OK, "{}");
		});

		var (loaded, _, _) = await TpufLoader.LoadAsync(
			Client(limited),
			"w",
			null,
			[new JsonObject { ["id"] = 1 }],
			false,
			10,
			null,
			TimeSpan.Zero,
			CancellationToken.None,
			retryDelay: TimeSpan.FromMilliseconds(1)
		);

		loaded.Should().Be(1);
		attempts.Should().Be(3);

		var bad = new Fake(
			(request, _) => request.Method == HttpMethod.Get ? (HttpStatusCode.NotFound, "{}") : (HttpStatusCode.BadRequest, """{"error":"no"}""")
		);
		var act =
			() => TpufLoader.LoadAsync(
				Client(bad),
				"w",
				null,
				[new JsonObject { ["id"] = 1 }],
				false,
				10,
				null,
				TimeSpan.Zero,
				CancellationToken.None,
				retryDelay: TimeSpan.FromMilliseconds(1)
			);
		await act.Should().ThrowAsync<HttpRequestException>();
		bad.Calls.Count(c => c.Method == "POST").Should().Be(1);
	}

	[Test]
	public async Task A_failed_status_check_after_the_last_write_does_not_fail_the_load()
	{
		// seen live: the rows were written, then the index-status request could not reach Turbopuffer
		var polls = 0;
		var fake = new Fake((request, _) =>
		{
			if (request.Method == HttpMethod.Post)
				return (HttpStatusCode.OK, "{}");
			polls++;
			return polls switch
			{
				1 => (HttpStatusCode.NotFound, "{}"),
				2 => (HttpStatusCode.ServiceUnavailable, """{"error":"unavailable"}"""),
				_ => (HttpStatusCode.OK, """{"index":{"status":"up-to-date"}}"""),
			};
		});

		var (loaded, indexed, _) = await TpufLoader.LoadAsync(
			Client(fake),
			"w",
			null,
			[new JsonObject { ["id"] = 1 }],
			false,
			10,
			null,
			TimeSpan.FromSeconds(30),
			CancellationToken.None
		);

		loaded.Should().Be(1);
		indexed.Should().BeTrue();
	}

	[Test]
	public void The_semantic_starter_files_add_a_semantic_and_a_hybrid_target_that_render()
	{
		var files = Wands.TurbopufferStarterFiles("w", semantic: true).ToDictionary(f => f.Path, f => f.Content);

		JudyConfig.Parse(files["judy.yaml"], ".").Targets.Keys.Should().BeEquivalentTo("lexical", "semantic", "hybrid");
		var request = new Nullean.Judy.Running.SearchRequest("salon chair", 7, new Dictionary<string, string>());
		var semantic = JsonTemplate.Render(JsonNode.Parse(files["queries/semantic.json"])!, request);
		var hybrid = JsonTemplate.Render(JsonNode.Parse(files["queries/hybrid.json"])!, request);

		semantic["rank_by"]!.ToJsonString().Should().Be("""["product_semantic","ANN",["Embed","salon chair"]]""");
		semantic["limit"]!.GetValue<int>().Should().Be(7);
		hybrid["rerank_by"]!.ToJsonString().Should().Be("""["RRF"]""");
		hybrid["queries"]!.AsArray().Should().HaveCount(2);
		hybrid["queries"]![0]!["rank_by"]![0]!.GetValue<string>().Should().Be("Sum");
		hybrid["queries"]![1]!["limit"]!.GetValue<int>().Should().Be(7);
		RankBy.Mode(hybrid).Should().Be("hybrid");
		RankBy.Mode(semantic).Should().Be("semantic");
		Wands.TurbopufferStarterFiles("w").Select(f => f.Path).Should().BeEquivalentTo("judy.yaml", "queries/lexical.json");
	}

	[Test]
	public void An_embed_model_is_refused_for_elasticsearch_and_without_a_place_to_load_it_still_writes_three_targets()
	{
		var (code1, _, error1, dir1) = Import(o => o, backend: "elasticsearch", embedModel: "m");
		var (code2, output2, _, dir2) = Import(o => o, embedModel: "m");
		try
		{
			code1.Should().NotBe(ExitCode.Ok);
			error1.Should().Contain("--embed-model is for --backend turbopuffer");
			code2.Should().Be(ExitCode.Ok);
			output2.Should().Contain("lexical, semantic and hybrid");
			JudyConfig.Load(Path.Combine(dir2, "out", "judy.yaml")).Targets.Keys.Should().BeEquivalentTo("lexical", "semantic", "hybrid");
		}
		finally
		{
			Directory.Delete(dir1, true);
			Directory.Delete(dir2, true);
		}
	}

	// ---- the command ----

	private static (int Code, string Out, string Err, string Dir) Import(
		Func<string, string> args,
		string? region = null,
		string backend = "turbopuffer",
		string? url = null,
		string? embedModel = null,
		string? apiKey = null
	)
	{
		var dir = Directory.CreateTempSubdirectory("judy-wands-tpuf-").FullName;
		File.WriteAllText(Path.Combine(dir, "query.csv"), "query_id\tquery\tquery_class\n0\tsalon chair\tMassage Chairs\n");
		File.WriteAllText(Path.Combine(dir, "label.csv"), "id\tquery_id\tproduct_id\tlabel\n0\t0\t7\tExact\n");
		File.WriteAllText(Path.Combine(dir, "product.csv"), Products);
		var output = new StringWriter();
		var error = new StringWriter();
		var code = new JudyCli(output, error, dir, _ => null)
			.ImportWandsAsync(
				".",
				args("out"),
				null,
				null,
				url,
				apiKey,
				null,
				"judy-wands",
				false,
				null,
				false,
				CancellationToken.None,
				backend,
				region,
				embedModel
			)
			.GetAwaiter()
			.GetResult();
		return (code, output.ToString(), error.ToString(), dir);
	}

	[Test]
	public void Without_a_place_to_load_the_command_writes_the_config_and_loads_nothing()
	{
		var (code, output, _, dir) = Import(o => o);
		try
		{
			code.Should().Be(ExitCode.Ok);
			output.Should().Contain("targets lexical on judy-wands").And.Contain("nothing was loaded: pass --region");
			output.Should().Contain("only the lexical target is written").And.Contain("--embed-model");
			JudyConfig.Load(Path.Combine(dir, "out", "judy.yaml")).Targets.Keys.Should().BeEquivalentTo("lexical");
			File.Exists(Path.Combine(dir, "out", "wands.judgements.yaml")).Should().BeTrue();
			File.Exists(Path.Combine(dir, "out", "wands.products.ndjson")).Should().BeFalse("there is no Elasticsearch bulk file for Turbopuffer");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public void A_region_with_no_key_in_the_environment_stops_before_any_write_and_names_the_variable()
	{
		var (code, _, error, dir) = Import(o => o, region: "gcp-us-central1", apiKey: "env:JUDY_TEST_KEY_THAT_IS_NEVER_SET");
		try
		{
			code.Should().NotBe(ExitCode.Ok);
			error.Should().Contain("JUDY_TEST_KEY_THAT_IS_NEVER_SET").And.Contain("not set");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public void Region_is_refused_for_elasticsearch_and_a_region_and_a_url_together_are_refused()
	{
		var (code1, _, error1, dir1) = Import(o => o, region: "r", backend: "elasticsearch");
		var (code2, _, error2, dir2) = Import(o => o, region: "r", url: "http://x");
		try
		{
			code1.Should().NotBe(ExitCode.Ok);
			error1.Should().Contain("--region is for --backend turbopuffer");
			code2.Should().NotBe(ExitCode.Ok);
			error2.Should().Contain("not more than one");
		}
		finally
		{
			Directory.Delete(dir1, true);
			Directory.Delete(dir2, true);
		}
	}
}
