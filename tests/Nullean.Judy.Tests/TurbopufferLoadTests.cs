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
	private static Fake Server(bool exists = false, string indexStatus = "up-to-date")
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
			return (HttpStatusCode.OK, """{"status":"OK","rows_affected":2}""");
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

		var (loaded, indexed) = await TpufLoader.LoadAsync(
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

		var (loaded, indexed) = await TpufLoader.LoadAsync(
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

	// ---- the command ----

	private static (int Code, string Out, string Err, string Dir) Import(
		Func<string, string> args,
		string? region = null,
		string backend = "turbopuffer",
		string? url = null
	)
	{
		var dir = Directory.CreateTempSubdirectory("judy-wands-tpuf-").FullName;
		File.WriteAllText(Path.Combine(dir, "query.csv"), "query_id\tquery\tquery_class\n0\tsalon chair\tMassage Chairs\n");
		File.WriteAllText(Path.Combine(dir, "label.csv"), "id\tquery_id\tproduct_id\tlabel\n0\t0\t7\tExact\n");
		File.WriteAllText(Path.Combine(dir, "product.csv"), Products);
		var output = new StringWriter();
		var error = new StringWriter();
		var code = new JudyCli(output, error, dir, _ => null)
			.ImportWandsAsync(".", args("out"), null, null, url, null, null, "judy-wands", false, null, false, CancellationToken.None, backend, region)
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
			output.Should().Contain("target lexical on judy-wands").And.Contain("nothing was loaded: pass --region");
			output.Should().Contain("only the lexical target is written for Turbopuffer");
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
		var (code, _, error, dir) = Import(o => o, region: "gcp-us-central1");
		try
		{
			code.Should().NotBe(ExitCode.Ok);
			error.Should().Contain("TURBOPUFFER_API_KEY").And.Contain("not set");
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
