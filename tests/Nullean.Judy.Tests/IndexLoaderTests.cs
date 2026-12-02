using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Elasticsearch;

namespace Nullean.Judy.Tests;

public class IndexLoaderTests
{
	private sealed class Cluster(bool exists, Func<string, bool>? bulkFails = null) : HttpMessageHandler
	{
		public List<(string Method, string Path, string Body)> Calls { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			var path = request.RequestUri!.AbsolutePath;
			Calls.Add((request.Method.Method, path, body));
			if (request.Method == HttpMethod.Head)
				return new HttpResponseMessage(exists ? HttpStatusCode.OK : HttpStatusCode.NotFound);
			var text = path.EndsWith("/_bulk", StringComparison.Ordinal) && bulkFails?.Invoke(body) == true
				? """{"errors":true,"items":[{"index":{"_id":"2","error":{"type":"mapper_parsing_exception","reason":"bad field"}}}]}"""
				: """{"errors":false,"acknowledged":true}""";
			return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
		}
	}

	private static EsClient Client(Cluster cluster) => new("http://es.test:9200", "k", null, null, handler: cluster);

	private static IEnumerable<string> Lines(int documents) =>
		Enumerable.Range(1, documents).SelectMany(i => new[] { "{\"index\":{\"_id\":\"" + i + "\"}}", "{\"product_id\":\"" + i + "\"}" });

	[Test]
	public async Task It_creates_the_index_loads_in_batches_and_refreshes()
	{
		var cluster = new Cluster(exists: false);
		List<int> progress = [];

		var loaded = await IndexLoader.LoadAsync(
			Client(cluster),
			"judy-wands",
			IndexLoader.WandsMappings(true, null),
			Lines(5),
			false,
			2,
			progress.Add,
			CancellationToken.None
		);

		loaded.Should().Be(5);
		progress.Should().Equal(2, 4, 5);
		cluster
			.Calls
			.Select(c => $"{c.Method} {c.Path}")
			.Should()
			.Equal(
				"HEAD /judy-wands",
				"PUT /judy-wands",
				"POST /judy-wands/_bulk",
				"POST /judy-wands/_bulk",
				"POST /judy-wands/_bulk",
				"POST /judy-wands/_refresh"
			);
		JsonNode.Parse(cluster.Calls[1].Body)!["mappings"]!["properties"]!["product_semantic"]!["type"]!.GetValue<string>().Should().Be("semantic_text");
		cluster.Calls[^1].Body.Should().BeEmpty("Elasticsearch rejects a refresh that has a body");
		cluster.Calls[2].Body.Split('\n', StringSplitOptions.RemoveEmptyEntries).Should().HaveCount(4);
	}

	[Test]
	public async Task An_existing_index_is_an_error_unless_it_is_recreated()
	{
		var cluster = new Cluster(exists: true);

		var act = async () => await IndexLoader.LoadAsync(Client(cluster), "judy-wands", [], Lines(1), false, 10, null, CancellationToken.None);

		(await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("--recreate");
		cluster.Calls.Should().ContainSingle("nothing is deleted or created when the index is in the way");

		var again = new Cluster(exists: true);
		await IndexLoader.LoadAsync(Client(again), "judy-wands", [], Lines(1), true, 10, null, CancellationToken.None);
		again.Calls.Select(c => c.Method).Take(3).Should().Equal("HEAD", "DELETE", "PUT");
	}

	[Test]
	public async Task Rejected_documents_are_reported_with_the_reason()
	{
		var cluster = new Cluster(exists: false, _ => true);

		var act = async () => await IndexLoader.LoadAsync(Client(cluster), "i", [], Lines(3), false, 10, null, CancellationToken.None);

		(await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("bad field").And.Contain("2");
	}

	[Test]
	public void Without_semantic_the_mapping_has_no_semantic_field_and_no_copy_to()
	{
		var plain = IndexLoader.WandsMappings(false, null).ToJsonString();
		var named = IndexLoader.WandsMappings(true, ".elser-2-elastic").ToJsonString();

		plain.Should().NotContain("semantic").And.NotContain("copy_to");
		named.Should().Contain("\"inference_id\":\".elser-2-elastic\"");
	}
}
