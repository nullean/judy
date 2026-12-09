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

	[Test]
	public async Task Suggest_says_it_works_on_the_elasticsearch_kinds_only()
	{
		using var s = new Scratch();

		var code = await s.Cli(s.Target(Server())).SuggestAsync(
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
			CancellationToken.None
		);

		code.Should().NotBe(ExitCode.Ok);
		s.Err.ToString().Should().Contain("suggest works on dsl, esql and builder targets; t is tpuf");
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

	[Test]
	public async Task Init_refuses_a_backend_it_does_not_know()
	{
		using var s = new Scratch();

		var code = await s.Cli(s.Target(Server())).InitAsync("p", null, null, "live", null, "x", false, CancellationToken.None, backend: "solr");

		code.Should().NotBe(ExitCode.Ok);
		s.Err.ToString().Should().Contain("--backend 'solr' is not known; use one of elasticsearch, turbopuffer.");
	}
}
