using System.Net;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Configuration;
using Nullean.Judy.Import;
using Nullean.Judy.Model;

namespace Nullean.Judy.Tests;

public class WandsTests
{
	private const string Queries = "query_id\tquery\tquery_class\n0\tsalon chair\tMassage Chairs\n1\tsmart coffee table\tCoffee & Cocktail Tables\n";
	private const string Labels = "id\tquery_id\tproduct_id\tlabel\n0\t0\t25434\tExact\n1\t0\t12088\tIrrelevant\n2\t0\t7\tPartial\n3\t1\t7\tExact\n";

	[Test]
	public void Labels_become_grades_3_1_and_0_keyed_by_product_id()
	{
		var set = Wands.ToSet(Queries, Labels);

		set.Queries.Select(q => q.Id).Should().Equal("0", "1");
		set.Queries[0].Q.Should().Be("salon chair");
		set.Queries[0].Ratings.Select(r => (r.Key, r.Value)).Should().Equal(("25434", 3), ("12088", 0), ("7", 1));
		set.Queries[1].Ratings.Should().ContainSingle().Which.Should().Be(new KeyValuePair<string, int>("7", 3));
		set.Description.Should().Contain("MIT");
	}

	[Test]
	public void A_product_labelled_twice_for_a_query_collapses_to_the_higher_grade_in_either_order()
	{
		var a = Wands.ToSet(
			Queries,
			"id\tquery_id\tproduct_id\tlabel\n0\t0\t5\tPartial\n1\t0\t5\tExact\n2\t0\t6\tExact\n3\t0\t6\tExact\n",
			out var dupA,
			out var confA
		);
		var b = Wands.ToSet(Queries, "id\tquery_id\tproduct_id\tlabel\n0\t0\t5\tExact\n1\t0\t5\tPartial\n", out _, out var confB);

		a.Queries[0].Ratings.Select(r => (r.Key, r.Value)).Should().Equal(("5", 3), ("6", 3));
		(dupA, confA).Should().Be((2, 1));
		b.Queries[0].Ratings.Should().ContainSingle().Which.Value.Should().Be(3);
		confB.Should().Be(1);
	}

	[Test]
	public void The_set_survives_a_yaml_round_trip_with_numeric_ids_as_keys()
	{
		var set = Wands.ToSet(Queries, Labels);

		var back = JudgementSet.Parse(set.ToYaml());

		back.Queries.Select(q => q.Id).Should().Equal("0", "1");
		back.Queries[0].Ratings.Select(r => (r.Key, r.Value)).Should().Equal(("25434", 3), ("12088", 0), ("7", 1));
	}

	[Test]
	public void Bad_input_is_reported_with_the_file_and_line()
	{
		var unknown = () => Wands.ToSet(Queries, "id\tquery_id\tproduct_id\tlabel\n0\t0\t1\tMaybe\n");
		unknown.Should().Throw<FormatException>().WithMessage("*Maybe*");
		var columns = () => Wands.ToSet(Queries, "id\tquery_id\tproduct_id\tlabel\n0\t0\t1\n");
		columns.Should().Throw<FormatException>().WithMessage("label.csv line 2*expected 4*found 3*");
		var orphan = () => Wands.ToSet(Queries, "id\tquery_id\tproduct_id\tlabel\n0\t99\t1\tExact\n");
		orphan.Should().Throw<FormatException>().WithMessage("*query 99*");
	}

	[Test]
	public void Products_become_bulk_actions_with_numbers_and_empty_fields_left_out()
	{
		var products = "product_id\tproduct_name\tproduct_class\tcategory hierarchy\tproduct_description\tproduct_features\trating_count\taverage_rating\treview_count\n" +
			"0\tsolid wood bed\tBeds\tFurniture / Beds & Headboards\tgood \"sleep\"\t\t12.0\t4.5\t3.0\n" + "1\tlamp\t\t\t\t\t\t\t\n";

		var lines = Wands.ToBulk(products).ToList();

		lines.Should().HaveCount(4);
		lines[0].Should().Be("""{"index":{"_id":"0"}}""");
		var doc = JsonNode.Parse(lines[1])!;
		doc["product_id"]!.GetValue<string>().Should().Be("0");
		doc["category_hierarchy"]!.GetValue<string>().Should().Be("Furniture / Beds & Headboards");
		doc["product_description"]!.GetValue<string>().Should().Be("good \"sleep\"");
		doc["average_rating"]!.GetValue<double>().Should().Be(4.5);
		((JsonObject)doc).ContainsKey("product_features").Should().BeFalse();
		var bare = JsonNode.Parse(lines[3])!.AsObject();
		bare.Select(p => p.Key).Should().Equal("product_id", "product_name");
	}

	[Test]
	public void The_import_command_writes_the_set_and_the_bulk_file()
	{
		var dir = Directory.CreateTempSubdirectory("judy-wands-").FullName;
		try
		{
			File.WriteAllText(Path.Combine(dir, "query.csv"), Queries);
			File.WriteAllText(Path.Combine(dir, "label.csv"), Labels);
			File.WriteAllText(
				Path.Combine(dir, "product.csv"),
				"product_id\tproduct_name\tproduct_class\tcategory hierarchy\tproduct_description\tproduct_features\trating_count\taverage_rating\treview_count\n7\tchair\tChairs\t\t\t\t1\t2\t3\n"
			);
			var output = new StringWriter();

			var code = new JudyCli(output, new StringWriter(), dir, _ => null)
				.ImportWandsAsync(".", "out", null, null, null, null, null, "judy-wands", false, null, false, CancellationToken.None)
				.GetAwaiter()
				.GetResult();

			code.Should().Be(ExitCode.Ok);
			output.ToString().Should().Contain("2 queries, 4 judgements").And.Contain("1 products");
			File.ReadAllLines(Path.Combine(dir, "out", "wands.products.ndjson")).Should().HaveCount(2);
			JudgementSet.Load(Path.Combine(dir, "out", "wands.judgements.yaml")).Queries.Should().HaveCount(2);

			var missing = new JudyCli(output, new StringWriter(), dir, _ => null)
				.ImportWandsAsync("nowhere", null, null, null, null, null, null, "judy-wands", false, null, false, CancellationToken.None)
				.GetAwaiter()
				.GetResult();
			missing.Should().Be(ExitCode.Usage);
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	[Arguments(true, new[] { "lexical", "semantic", "hybrid" })]
	[Arguments(false, new[] { "lexical" })]
	public void The_starter_files_are_a_config_judy_loads_and_a_request_per_target(bool semantic, string[] targets)
	{
		var dir = Directory.CreateTempSubdirectory("judy-wands-config-").FullName;
		try
		{
			var files = Wands.StarterFiles("my-wands", semantic);
			foreach (var (path, content) in files)
			{
				Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(dir, path))!);
				File.WriteAllText(Path.Combine(dir, path), content);
			}

			var config = JudyConfig.Load(Path.Combine(dir, "judy.yaml"));

			config.Targets.Keys.Should().BeEquivalentTo(targets);
			files.Select(f => f.Path).Should().BeEquivalentTo(["judy.yaml", .. targets.Select(t => $"queries/{t}.json")]);
			foreach (var (path, content) in files.Where(f => f.Path.EndsWith(".json", StringComparison.Ordinal)))
			{
				var request = JsonNode.Parse(content)!;
				content.Should().Contain("{{query}}").And.Contain("{{size}}", path);
				request["_source"]!.AsArray().Select(n => n!.GetValue<string>()).Should().Contain("product_id");
			}

			files.Single(f => f.Path == "judy.yaml").Content.Should().Contain("index: my-wands").And.Contain("env:ES_URL").And.Contain("env:ES_API_KEY");
			config.Connections["live"].Backend.Should().Be("elasticsearch");
			files.Single(f => f.Path == "judy.yaml").Content.Should().Contain("connections:").And.NotContain("clusters:");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public void The_starter_requests_are_the_ones_the_wands_validation_runs()
	{
		var root = new DirectoryInfo(AppContext.BaseDirectory);
		while (root is not null && !Directory.Exists(Path.Combine(root.FullName, "validation", "wands", "queries")))
			root = root.Parent;
		root.Should().NotBeNull("the test reads validation/wands/queries from the repository");

		foreach (var (path, content) in Wands.StarterFiles("judy-wands", semantic: true).Where(f => f.Path.EndsWith(".json", StringComparison.Ordinal)))
		{
			var validated = JsonNode.Parse(File.ReadAllText(Path.Combine(root!.FullName, "validation", "wands", path)));
			JsonNode.DeepEquals(JsonNode.Parse(content), validated).Should().BeTrue(path);
		}
	}

	[Test]
	public void The_import_command_writes_a_config_that_runs_and_leaves_one_that_exists_alone()
	{
		var dir = Directory.CreateTempSubdirectory("judy-wands-cmd-").FullName;
		try
		{
			File.WriteAllText(Path.Combine(dir, "query.csv"), Queries);
			File.WriteAllText(Path.Combine(dir, "label.csv"), Labels);
			File.WriteAllText(
				Path.Combine(dir, "product.csv"),
				"product_id\tproduct_name\tproduct_class\tcategory hierarchy\tproduct_description\tproduct_features\trating_count\taverage_rating\treview_count\n7\tchair\tChairs\t\t\t\t1\t2\t3\n"
			);
			var output = new StringWriter();

			int Import(string outDirectory, bool noSemantic = false) =>
				new JudyCli(output, new StringWriter(), dir, _ => null)
					.ImportWandsAsync(".", outDirectory, null, null, null, null, null, "judy-wands", noSemantic, null, false, CancellationToken.None)
					.GetAwaiter()
					.GetResult();

			Import("fresh").Should().Be(ExitCode.Ok);
			JudyConfig.Load(Path.Combine(dir, "fresh", "judy.yaml")).Targets.Keys.Should().BeEquivalentTo("lexical", "semantic", "hybrid");
			File.Exists(Path.Combine(dir, "fresh", "queries", "hybrid.json")).Should().BeTrue();
			output.ToString().Should().Contain("targets lexical, semantic and hybrid").And.Contain("judy improve --run");

			Import("lexical-only", noSemantic: true).Should().Be(ExitCode.Ok);
			JudyConfig.Load(Path.Combine(dir, "lexical-only", "judy.yaml")).Targets.Keys.Should().BeEquivalentTo("lexical");
			File.Exists(Path.Combine(dir, "lexical-only", "queries", "semantic.json")).Should().BeFalse();

			Directory.CreateDirectory(Path.Combine(dir, "mine"));
			File.WriteAllText(Path.Combine(dir, "mine", "judy.yaml"), "# mine\nclusters: {}\ntargets: {}\n");
			Import("mine").Should().Be(ExitCode.Ok);
			File.ReadAllText(Path.Combine(dir, "mine", "judy.yaml")).Should().Be("# mine\nclusters: {}\ntargets: {}\n");
			Directory.Exists(Path.Combine(dir, "mine", "queries")).Should().BeFalse();
			output.ToString().Should().Contain("already exists, so it is left as it is");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	private sealed class Files(Func<string, HttpStatusCode> status) : HttpMessageHandler
	{
		public List<string> Urls { get; } = [];

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var url = request.RequestUri!.ToString();
			Urls.Add(url);
			var code = status(url);
			var text = url.EndsWith("query.csv", StringComparison.Ordinal) ? Queries : url.EndsWith("label.csv", StringComparison.Ordinal) ? Labels : "p";
			return Task.FromResult(new HttpResponseMessage(code) { Content = new StringContent(text) });
		}
	}

	[Test]
	public async Task The_download_reads_the_three_files_at_the_pinned_commit()
	{
		var files = new Files(_ => HttpStatusCode.OK);

		var source = await Wands.DownloadAsync(new HttpClient(files), Wands.DefaultCommit, CancellationToken.None);

		source.Queries.Should().Be(Queries);
		source.Labels.Should().Be(Labels);
		files.Urls.Should().HaveCount(3).And.AllSatisfy(u => u.Should().Contain("/WANDS/" + Wands.DefaultCommit + "/dataset/"));
		Wands.DefaultCommit.Should().HaveLength(40);
	}

	[Test]
	public async Task A_commit_that_does_not_exist_is_a_usage_error_that_says_so()
	{
		var missing = async () => await Wands.DownloadAsync(new HttpClient(new Files(_ => HttpStatusCode.NotFound)), "nope", CancellationToken.None);
		var odd = async () => await Wands.DownloadAsync(new HttpClient(new Files(_ => HttpStatusCode.OK)), "a b?x=1", CancellationToken.None);

		(await missing.Should().ThrowAsync<FormatException>()).Which.Message.Should().Contain("no query.csv at 'nope'");
		await odd.Should().ThrowAsync<FormatException>();
	}
}
