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

	private static EsClient Client(Fake fake, string? apiKey = "k3y") => new("http://es.test:9200", apiKey, null, null, handler: fake);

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
	public async Task Describing_an_index_reads_its_mapping_and_settings()
	{
		var fake = new Fake(
			(request, _) => request.RequestUri!.AbsolutePath.EndsWith("/_mapping", StringComparison.Ordinal)
				? (HttpStatusCode.OK, """{"docs":{"mappings":{"properties":{"title":{"type":"text","analyzer":"english"}}}}}""")
				: (HttpStatusCode.OK, """{"docs":{"settings":{"index":{"number_of_shards":"1"}}}}""")
		);
		var target = new DslTarget("d", Client(fake), "docs", JsonNode.Parse("""{"query":{"match_all":{}}}""")!, Fields);

		var text = await target.DescribeIndexAsync(CancellationToken.None);

		fake.Calls.Select(c => (c.Method, c.Path)).Should().Equal(("GET", "/docs/_mapping"), ("GET", "/docs/_settings"));
		text.Should().Contain("title: text analyzer=english").And.Contain("number_of_shards: 1");
	}

	[Test]
	public async Task An_esql_target_describes_the_index_in_its_from_command_and_not_a_parameter()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, "{}"));
		var named = new EsqlTarget("e", Client(fake), "FROM docs,more METADATA _score\n| WHERE MATCH(title, ?query)", Fields);
		var parameter = new EsqlTarget("e", Client(fake), "FROM ??idx | LIMIT ?size", Fields);

		await named.DescribeIndexAsync(CancellationToken.None);
		var none = await parameter.DescribeIndexAsync(CancellationToken.None);

		fake.Calls[0].Path.Should().Be("/docs,more/_mapping");
		none.Should().BeNull();
		fake.Calls.Should().HaveCount(2);
	}

	[Test]
	public async Task A_refused_read_carries_the_status_and_the_method()
	{
		var fake = new Fake((_, _) => (HttpStatusCode.Forbidden, """{"error":{"type":"security_exception","reason":"no view_index_metadata"}}"""));
		var target = new DslTarget("d", Client(fake), "docs", JsonNode.Parse("{}")!, Fields);

		var act = async () => await target.DescribeIndexAsync(CancellationToken.None);

		(await act.Should().ThrowAsync<HttpRequestException>())
			.Which
			.Message
			.Should()
			.Contain("GET /docs/_mapping returned 403")
			.And
			.Contain("view_index_metadata");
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
			await using var target = new BuilderTarget(
				"b",
				Client(fake),
				"docs",
				Fields,
				["bash", script],
				Path.GetTempPath(),
				TimeSpan.FromSeconds(10),
				longLived: true
			);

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
			await using var target = new BuilderTarget("b", Client(fake), "docs", Fields, ["./builder.sh"], dir, TimeSpan.FromSeconds(10), longLived: true);

			var outcome = await target.SearchAsync(new Nullean.Judy.Running.SearchRequest("q", 3, new Dictionary<string, string>()), CancellationToken.None);

			outcome.Hits.Single().Id.Should().Be("/rel");
			outcome.Mode.Should().Be("semantic");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public async Task A_per_query_builder_is_started_for_each_query_and_can_answer_from_the_environment()
	{
		if (OperatingSystem.IsWindows())
			return;
		var fake = new Fake((_, _) => (HttpStatusCode.OK, """{"hits":{"hits":[{"_id":"1","_source":{"url":"/once","title":"T"}}]}}"""));
		// never reads standard input and writes no id: the query, size and a parameter come from the environment
		var script = Path.Combine(Path.GetTempPath(), $"judy-once-{Guid.NewGuid():N}.sh");
		await File.WriteAllTextAsync(
			script,
			"#!/bin/bash\necho \"{\\\"dsl\\\":{\\\"query\\\":{\\\"match\\\":{\\\"t\\\":\\\"$JUDY_QUERY\\\"}},\\\"pid\\\":$$,\\\"size\\\":$JUDY_SIZE,\\\"boost\\\":\\\"$JUDY_PARAM_TITLE_BOOST\\\"}}\"\n"
		);
		try
		{
			await using var target = new BuilderTarget("b", Client(fake), "docs", Fields, ["bash", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));
			var parameters = new Dictionary<string, string> { ["title-boost"] = "3" };

			var first = await target.SearchAsync(new Nullean.Judy.Running.SearchRequest("red chair", 7, parameters, "q1"), CancellationToken.None);
			var second = await target.SearchAsync(new Nullean.Judy.Running.SearchRequest("red chair", 7, parameters, "q2"), CancellationToken.None);

			first.Hits.Single().Id.Should().Be("/once");
			first.RequestJson.Should().Contain("\"t\":\"red chair\"").And.Contain("\"size\":7").And.Contain("\"boost\":\"3\"");
			first.RequestJson.Should().NotBe(second.RequestJson, "each query runs a new process, so the pid differs");
		}
		finally
		{
			File.Delete(script);
		}
	}

	[Test]
	public async Task A_builder_target_looks_pages_up_by_id_in_the_index_its_builder_names()
	{
		if (OperatingSystem.IsWindows())
			return;
		var fake = new Fake((_, _) => (HttpStatusCode.OK, """{"hits":{"hits":[{"_id":"1","_source":{"url":"/docs/a","title":"A"}}]}}"""));
		var script = Path.Combine(Path.GetTempPath(), $"judy-lookup-{Guid.NewGuid():N}.sh");
		await File.WriteAllTextAsync(script, "#!/bin/bash\necho '{\"index\":\"named-index\",\"dsl\":{\"query\":{\"match_all\":{}}}}'\n");
		try
		{
			await using var target = new BuilderTarget("b", Client(fake), null, Fields, ["bash", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));

			var found = await target.LookupAsync(["/docs/a", "/docs/missing"], CancellationToken.None);

			found.Select(h => h.Id).Should().Equal("/docs/a");
			fake.Calls.Last().Path.Should().StartWith("/named-index/_search");
			fake.Calls.Last().Body.Should().Contain("\"terms\"").And.Contain("\"url\"").And.Contain("/docs/missing");
		}
		finally
		{
			File.Delete(script);
		}
	}

	[Test]
	public async Task A_builder_that_lists_retries_has_them_run_in_order_until_a_page_has_hits()
	{
		if (OperatingSystem.IsWindows())
			return;
		var fake = new Fake(
			(_, body) =>
				(HttpStatusCode.OK, body.Contains("\"retry2\"", StringComparison.Ordinal)
					? """{"hits":{"hits":[{"_id":"1","_source":{"url":"/found","title":"T"}}]}}"""
					: """{"hits":{"hits":[]}}""")
		);
		var script = Path.Combine(Path.GetTempPath(), $"judy-retry-{Guid.NewGuid():N}.sh");
		await File.WriteAllTextAsync(
			script,
			"#!/bin/bash\necho '{\"dsl\":{\"query\":{\"match\":{\"t\":\"first\"}}},\"retries\":[{\"query\":{\"match\":{\"t\":\"retry1\"}}},{\"query\":{\"match\":{\"t\":\"retry2\"}}},{\"query\":{\"match\":{\"t\":\"retry3\"}}}]}'\n"
		);
		try
		{
			await using var target = new BuilderTarget("b", Client(fake), "docs", Fields, ["bash", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));

			var outcome = await target.SearchAsync(new Nullean.Judy.Running.SearchRequest("q", 3, new Dictionary<string, string>()), CancellationToken.None);

			outcome.Hits.Single().Id.Should().Be("/found");
			outcome.RequestJson.Should().Contain("retry2");
			fake.Calls.Select(c => c.Body).Should().HaveCount(3, "the first request and two retries ran; retry3 was not needed");
		}
		finally
		{
			File.Delete(script);
		}
	}

	[Test]
	public async Task A_builder_whose_first_page_has_hits_does_not_run_its_retries()
	{
		if (OperatingSystem.IsWindows())
			return;
		var fake = new Fake((_, _) => (HttpStatusCode.OK, """{"hits":{"hits":[{"_id":"1","_source":{"url":"/first","title":"T"}}]}}"""));
		var script = Path.Combine(Path.GetTempPath(), $"judy-retry-{Guid.NewGuid():N}.sh");
		await File.WriteAllTextAsync(script, "#!/bin/bash\necho '{\"dsl\":{\"query\":{\"match_all\":{}}},\"retries\":[{\"query\":{\"match_none\":{}}}]}'\n");
		try
		{
			await using var target = new BuilderTarget("b", Client(fake), "docs", Fields, ["bash", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));

			var outcome = await target.SearchAsync(new Nullean.Judy.Running.SearchRequest("q", 3, new Dictionary<string, string>()), CancellationToken.None);

			outcome.Hits.Single().Id.Should().Be("/first");
			fake.Calls.Should().HaveCount(1);
		}
		finally
		{
			File.Delete(script);
		}
	}

	private static async Task<(DerivedTemplate? Template, Exception? Error, Fake Fake)> DeriveAsync(string scriptBody)
	{
		var fake = new Fake((_, _) => (HttpStatusCode.OK, """{"hits":{"hits":[]}}"""));
		var script = Path.Combine(Path.GetTempPath(), $"judy-derive-{Guid.NewGuid():N}.sh");
		await File.WriteAllTextAsync(script, "#!/bin/bash\n" + scriptBody + "\n");
		try
		{
			await using var target = new BuilderTarget("b", Client(fake), "docs", Fields, ["bash", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));
			try
			{
				return (await target.DeriveTemplateAsync(7, new Dictionary<string, string>(), CancellationToken.None), null, fake);
			}
			catch (InvalidOperationException e)
			{
				return (null, e, fake);
			}
		}
		finally
		{
			File.Delete(script);
		}
	}

	[Test]
	public async Task A_builder_whose_request_only_holds_the_query_text_becomes_a_template_without_searching()
	{
		if (OperatingSystem.IsWindows())
			return;

		var (template, error, fake) = await DeriveAsync(
			"echo \"{\\\"dsl\\\":{\\\"size\\\":$JUDY_SIZE,\\\"query\\\":{\\\"match\\\":{\\\"t\\\":\\\"$JUDY_QUERY\\\"}}}}\""
		);

		error.Should().BeNull();
		template!.Index.Should().Be("docs");
		template.Template.Should().Contain("\"t\": \"{{query}}\"").And.Contain("\"size\": 7").And.NotContain("sentinel");
		fake.Calls.Should().BeEmpty("deriving a template asks the builder only; it sends nothing to the cluster");
	}

	[Test]
	public async Task A_builder_that_shapes_its_request_by_the_query_is_refused()
	{
		if (OperatingSystem.IsWindows())
			return;

		var (template, error, _) = await DeriveAsync(
			"case \"$JUDY_QUERY\" in *sentinel*) k=match ;; *) k=match_phrase ;; esac\n" +
				"echo \"{\\\"dsl\\\":{\\\"query\\\":{\\\"$k\\\":{\\\"t\\\":\\\"$JUDY_QUERY\\\"}}}}\""
		);

		template.Should().BeNull();
		error!.Message.Should().Contain("different request shape");
	}

	[Test]
	public async Task A_builder_that_rewrites_the_query_text_is_refused()
	{
		if (OperatingSystem.IsWindows())
			return;

		var (template, error, _) = await DeriveAsync(
			"first=${JUDY_QUERY%% *}\n" + "echo \"{\\\"dsl\\\":{\\\"query\\\":{\\\"match\\\":{\\\"t\\\":\\\"$first\\\"}}}}\""
		);

		template.Should().BeNull();
		error!.Message.Should().Contain("does not carry the query text unchanged");
	}

	[Test]
	public async Task A_builder_that_retries_becomes_a_template_that_lists_its_retries()
	{
		if (OperatingSystem.IsWindows())
			return;

		var (template, error, _) = await DeriveAsync(
			"echo \"{\\\"dsl\\\":{\\\"query\\\":{\\\"match\\\":{\\\"t\\\":\\\"$JUDY_QUERY\\\"}}},\\\"retries\\\":[{\\\"query\\\":{\\\"fuzzy\\\":{\\\"t\\\":\\\"$JUDY_QUERY\\\"}}}]}\""
		);

		error.Should().BeNull();
		var parsed = JsonNode.Parse(template!.Template)!;
		parsed["query"]!["match"]!["t"]!.GetValue<string>().Should().Be("{{query}}");
		parsed[DslTarget.RetriesKey]!.AsArray().Should().ContainSingle().Which!["query"]!["fuzzy"]!["t"]!.GetValue<string>().Should().Be("{{query}}");
	}

	[Test]
	public async Task A_builder_whose_retry_rewrites_the_query_text_is_refused()
	{
		if (OperatingSystem.IsWindows())
			return;

		var (template, error, _) = await DeriveAsync(
			"first=${JUDY_QUERY%% *}\n" +
				"echo \"{\\\"dsl\\\":{\\\"query\\\":{\\\"match\\\":{\\\"t\\\":\\\"$JUDY_QUERY\\\"}}},\\\"retries\\\":[{\\\"query\\\":{\\\"match\\\":{\\\"t\\\":\\\"$first\\\"}}}]}\""
		);

		template.Should().BeNull();
		error!.Message.Should().Contain("retry 1").And.Contain("does not carry the query text unchanged");
	}

	[Test]
	public async Task A_builder_that_shapes_its_request_by_the_length_of_the_query_is_refused()
	{
		if (OperatingSystem.IsWindows())
			return;

		// the same shape for the three-word stand-in and the three-word probe, a different one for one word and for eight
		var (template, error, _) = await DeriveAsync(
			"set -- $JUDY_QUERY\nif [ $# -eq 3 ]; then k=match; else k=prefix; fi\n" +
				"echo \"{\\\"dsl\\\":{\\\"query\\\":{\\\"$k\\\":{\\\"t\\\":\\\"$JUDY_QUERY\\\"}}}}\""
		);

		template.Should().BeNull();
		error!.Message.Should().Contain("different request shape").And.Contain("judyprobeone");
	}

	[Test]
	public async Task A_dsl_template_that_lists_retries_runs_them_in_order_and_sends_without_the_key()
	{
		var fake = new Fake(
			(_, body) =>
				(HttpStatusCode.OK, body.Contains("retry2 red", StringComparison.Ordinal)
					? """{"hits":{"hits":[{"_id":"1","_source":{"url":"/found","title":"T"}}]}}"""
					: """{"hits":{"hits":[]}}""")
		);
		var template =
			JsonNode.Parse(
				"""{"query":{"match":{"t":"{{query}}"}},"_judy_retries":[{"query":{"match":{"t":"retry1 {{query}}"}}},{"query":{"match":{"t":"retry2 {{query}}"}}},{"query":{"match":{"t":"retry3"}}}]}"""
			)!;
		var target = new DslTarget("d", Client(fake), "docs", template, Fields);

		var outcome = await target.SearchAsync(new Nullean.Judy.Running.SearchRequest("red", 3, new Dictionary<string, string>()), CancellationToken.None);

		outcome.Hits.Single().Id.Should().Be("/found");
		outcome.RequestJson.Should().Contain("retry2 red");
		fake.Calls.Should().HaveCount(3);
		fake.Calls.Select(c => c.Body).Should().AllSatisfy(b => b.Should().NotContain("_judy_retries"));
	}

	[Test]
	public async Task A_builder_that_answers_esql_is_refused()
	{
		if (OperatingSystem.IsWindows())
			return;

		var (template, error, _) = await DeriveAsync("echo '{\"esql\":\"FROM docs | LIMIT 1\"}'");

		template.Should().BeNull();
		error!.Message.Should().Contain("ES|QL");
	}

	[Test]
	public async Task A_per_query_builder_receives_the_request_on_standard_input_too()
	{
		if (OperatingSystem.IsWindows())
			return;
		var fake = new Fake((_, _) => (HttpStatusCode.OK, """{"hits":{"hits":[{"_id":"1","_source":{"url":"/stdin","title":"T"}}]}}"""));
		// cat only returns once judy closes standard input
		var script = Path.Combine(Path.GetTempPath(), $"judy-once-{Guid.NewGuid():N}.sh");
		await File.WriteAllTextAsync(
			script,
			"#!/bin/bash\nin=$(cat)\ncase \"$in\" in *'\"query\":\"lamp\"'*) echo '{\"dsl\":{\"query\":{\"match_all\":{}}}}' ;; *) echo '{\"error\":\"no query\"}' ;; esac\n"
		);
		try
		{
			await using var target = new BuilderTarget("b", Client(fake), "docs", Fields, ["bash", script], Path.GetTempPath(), TimeSpan.FromSeconds(10));

			var outcome = await target.SearchAsync(new Nullean.Judy.Running.SearchRequest("lamp", 3, new Dictionary<string, string>()), CancellationToken.None);

			outcome.Hits.Single().Id.Should().Be("/stdin");
		}
		finally
		{
			File.Delete(script);
		}
	}

	[Test]
	public async Task Eis_reads_a_server_sent_event_stream_through_the_transport()
	{
		var stream =
			"\uFEFFevent: message\ndata: {\"choices\":[{\"delta\":{\"content\":\"hel\"}}]}\n\nevent: message\ndata: {\"choices\":[{\"delta\":{\"content\":\"lo\"}}]}\n\ndata: [DONE]\n\n";
		var handler = new StreamHandler(stream);
		using var client = new EsClient("http://es.test:9200", "k", null, null, handler: handler);

		var answer = await new EisChat(client, ".model-chat_completion", "m").CompleteAsync("system", "user", CancellationToken.None);

		answer.Should().Be("hello");
		handler.Accept.Should().Be("text/event-stream");
	}

	private sealed class StreamHandler(string body) : HttpMessageHandler
	{
		public string? Accept { get; private set; }

		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			Accept = string.Join(",", request.Headers.Accept.Select(a => a.MediaType));
			return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "text/event-stream") });
		}
	}
}
