using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using AwesomeAssertions;
using Nullean.Judy.Elasticsearch;
using Nullean.Judy.Judging;
using Nullean.Judy.Targets;

namespace Nullean.Judy.Tests;

/// <summary>
/// The Elasticsearch targets against a fake server. These pin the request judy sends and how it reads the answer; they do not
/// prove Elasticsearch accepts the request, which needs a live cluster.
/// </summary>
public class ElasticsearchTests
{
	private sealed class Fake(Func<HttpRequestMessage, string, (HttpStatusCode, string)> answer) : HttpMessageHandler
	{
		public List<(string Method, string Path, string Body, string? Auth)> Calls { get; } = [];

		protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
			Calls.Add((request.Method.Method, request.RequestUri!.PathAndQuery, body, request.Headers.Authorization?.ToString()));
			var (status, text) = answer(request, body);
			return new HttpResponseMessage(status) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
		}
	}

	private static EsClient Client(Fake fake, string? apiKey = "k3y") => new(new HttpClient(fake), "http://es.test:9200", apiKey, null, null);

	private static readonly DocFields Fields = new("url", "title", ["body"]);

	[Test]
	public async Task Dsl_sends_the_body_with_size_and_reads_source_and_fields()
	{
		var fake = new Fake(
			(_, _) =>
				(HttpStatusCode.OK, """
			{"hits":{"hits":[
			 {"_id":"1","_score":2.5,"_source":{"url":"/a","title":"A","body":"alpha"}},
			 {"_id":"2","_score":1.0,"_source":{"title":"B"},"fields":{"url":["/b"]}}]}}
			""")
		);
		var body = (JsonObject)JsonNode.Parse("""{"query":{"match":{"title":"x"}}}""")!;

		var outcome = await EsExecutor.RunDslAsync(Client(fake), "docs", body, 7, Fields, CancellationToken.None);

		fake.Calls[0].Method.Should().Be("POST");
		fake.Calls[0].Path.Should().Be("/docs/_search");
		fake.Calls[0].Auth.Should().Be("ApiKey k3y");
		JsonNode.Parse(fake.Calls[0].Body)!["size"]!.GetValue<int>().Should().Be(7);
		outcome.Hits.Select(h => h.Id).Should().Equal("/a", "/b");
		outcome.Hits[0].Score.Should().Be(2.5);
		outcome.Hits[0].Text.Should().Contain("alpha");
		outcome.RequestJson.Should().Contain("\"size\":7");
	}

	[Test]
	public async Task Dsl_keeps_a_size_the_template_sets()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, """{"hits":{"hits":[]}}"""));

		await EsExecutor.RunDslAsync(
			Client(fake),
			"i",
			(JsonObject)JsonNode.Parse("""{"size":3,"query":{"match_all":{}}}""")!,
			50,
			Fields,
			CancellationToken.None
		);

		JsonNode.Parse(fake.Calls[0].Body)!["size"]!.GetValue<int>().Should().Be(3);
	}

	[Test]
	public async Task Esql_sends_only_the_parameters_the_query_uses_and_maps_rows_by_column()
	{
		var fake = new Fake(
			(_, _) =>
				(HttpStatusCode.OK, """
			{"columns":[{"name":"url","type":"keyword"},{"name":"title","type":"text"},{"name":"_score","type":"double"}],
			 "values":[["/a","A",3.5],["/b","B",1.25]]}
			""")
		);
		var request = new Nullean.Judy.Running.SearchRequest("how to", 5, new Dictionary<string, string> { ["boost"] = "2", ["unused"] = "x" });

		var outcome = await EsExecutor.RunEsqlAsync(
			Client(fake),
			"FROM docs METADATA _score | WHERE MATCH(title, ?query) | SORT _score DESC | LIMIT ?size",
			EsExecutor.Parameters(request),
			Fields,
			CancellationToken.None
		);

		fake.Calls[0].Path.Should().Be("/_query?format=json");
		var sent = JsonNode.Parse(fake.Calls[0].Body)!;
		var names = sent["params"]!.AsArray().Select(p => ((JsonObject)p!).First().Key).ToList();
		names.Should().BeEquivalentTo(["query", "size"]);
		sent["params"]!.AsArray().Single(p => ((JsonObject)p!).ContainsKey("size"))!["size"]!.GetValue<int>().Should().Be(5);
		outcome.Hits.Select(h => h.Id).Should().Equal("/a", "/b");
		outcome.Hits[0].Score.Should().Be(3.5);
	}

	[Test]
	public void Used_parameters_finds_single_and_double_question_mark_names()
	{
		EsExecutor.UsedParameters("FROM ??idx | WHERE MATCH(t, ?query) AND x > ?min | LIMIT ?size").Should().BeEquivalentTo(["idx", "query", "min", "size"]);
	}

	[Test]
	public async Task An_error_status_is_reported_with_elasticsearchs_message()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.BadRequest, """{"error":{"type":"parsing_exception","reason":"bad query"}}"""));

		var act = async () => await EsExecutor.RunDslAsync(Client(fake), "i", [], 5, Fields, CancellationToken.None);

		(await act.Should().ThrowAsync<Exception>()).Which.Message.Should().Contain("bad query");
	}

	[Test]
	public void Eis_stream_chunks_are_joined_and_truncation_is_detected()
	{
		var stream =
			"data: {\"choices\":[{\"delta\":{\"content\":\"[{\\\"doc\\\":\"}}]}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"\\\"d1\\\"}]\"},\"finish_reason\":\"stop\"}]}\n\ndata: [DONE]\n\n";
		EisChat.ReadStream(stream).Should().Be("[{\"doc\":\"d1\"}]");

		var cut = "data: {\"choices\":[{\"delta\":{\"content\":\"[{\"},\"finish_reason\":\"length\"}]}\n\n";
		var act = () => EisChat.ReadStream(cut);
		act.Should().Throw<JudgeTruncatedException>();
		var empty = () => EisChat.ReadStream("data: [DONE]\n\n");
		empty.Should().Throw<JudgeFormatException>();
	}

	[Test]
	public void Eis_stream_ignores_chunks_without_choices()
	{
		var stream =
			"data: {\"choices\":[],\"usage\":{\"total_tokens\":5}}\n\ndata: {\"choices\":[{\"delta\":{\"content\":\"hi\"}}]}\n\ndata: {\"choices\":[],\"usage\":{}}\n\ndata: [DONE]\n\n";
		EisChat.ReadStream(stream).Should().Be("hi");
	}

	[Test]
	public async Task The_builder_protocol_round_trips_through_a_real_process()
	{
		if (OperatingSystem.IsWindows())
			return;
		var fake = new Fake((_, body) => (HttpStatusCode.OK, """{"hits":{"hits":[{"_id":"1","_source":{"url":"/built","title":"T"}}]}}"""));
		// a bash builder: reads one JSON line per query and answers a DSL request that echoes nothing but a match query
		var script = Path.Combine(Path.GetTempPath(), $"judy-builder-{Guid.NewGuid():N}.sh");
		await File.WriteAllTextAsync(
			script,
			"#!/bin/bash\nwhile IFS= read -r line; do id=$(echo \"$line\" | sed -E 's/.*\"id\":([0-9]+).*/\\1/'); echo \"{\\\"id\\\":$id,\\\"dsl\\\":{\\\"query\\\":{\\\"match_all\\\":{}}}}\"; done\n"
		);
		try
		{
			await using var target = new BuilderTarget("b", Client(fake), "docs", Fields, ["bash", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));

			var outcome = await target.SearchAsync(new Nullean.Judy.Running.SearchRequest("q", 3, new Dictionary<string, string>()), CancellationToken.None);

			outcome.Hits.Single().Id.Should().Be("/built");
			outcome.RequestJson.Should().Contain("match_all");
		}
		finally
		{
			File.Delete(script);
		}
	}

	[Test]
	public async Task A_relative_builder_command_is_resolved_against_the_targets_folder()
	{
		if (OperatingSystem.IsWindows())
			return;
		var fake = new Fake((_, _) => (HttpStatusCode.OK, """{"hits":{"hits":[{"_id":"1","_source":{"url":"/rel","title":"T"}}]}}"""));
		var dir = Directory.CreateTempSubdirectory("judy-rel-").FullName;
		var script = Path.Combine(dir, "builder.sh");
		await File.WriteAllTextAsync(
			script,
			"#!/bin/bash\nwhile IFS= read -r line; do id=$(echo \"$line\" | sed -E 's/.*\"id\":([0-9]+).*/\\1/'); echo \"{\\\"id\\\":$id,\\\"mode\\\":\\\"semantic\\\",\\\"dsl\\\":{\\\"query\\\":{\\\"match_all\\\":{}}}}\"; done\n"
		);
		File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
		try
		{
			// judy's own working directory is not the builder's folder
			Directory.GetCurrentDirectory().Should().NotBe(dir);
			await using var target = new BuilderTarget("b", Client(fake), "docs", Fields, ["./builder.sh"], dir, TimeSpan.FromSeconds(10));

			var outcome = await target.SearchAsync(new Nullean.Judy.Running.SearchRequest("q", 3, new Dictionary<string, string>()), CancellationToken.None);

			outcome.Hits.Single().Id.Should().Be("/rel");
			outcome.Mode.Should().Be("semantic");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}
}
