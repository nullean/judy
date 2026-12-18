using AwesomeAssertions;
using Nullean.Judy.Backends;
using Nullean.Judy.Cli;
using Nullean.Judy.Configuration;
using Nullean.Judy.Elasticsearch;

namespace Nullean.Judy.Tests;

public class ConnectionsTests
{
	private const string Targets = "targets:\n  t: {dsl: {connection: main, index: docs, file: q.json}}\n";

	[Test]
	public void The_starter_judy_init_writes_for_elasticsearch_uses_connections_and_loads_back_as_one()
	{
		var mapping = System.Text.Json.Nodes.JsonNode.Parse("""{"docs":{"mappings":{"properties":{"title":{"type":"text"},"body":{"type":"text"}}}}}""")!;

		var start = StarterConfig.Propose(mapping, "docs", "live", "env:ES_URL", "env:ES_API_KEY");

		start.ConfigYaml.Should().Contain("connections:").And.NotContain("clusters:");
		var config = JudyConfig.Parse(start.ConfigYaml, ".");
		config.Connections["live"].Backend.Should().Be("elasticsearch");
		config.Targets["lexical"].Kind.Should().Be("dsl");
	}

	[Test]
	public void A_connection_names_its_backend()
	{
		var config = JudyConfig.Parse("connections:\n  main: {backend: elasticsearch, url: 'env:ES_URL', api_key: 'env:ES_API_KEY'}\n" + Targets, ".");

		var main = config.Connections["main"];
		main.Backend.Should().Be("elasticsearch");
		main.Get("url").Should().Be("env:ES_URL");
		main.Get("api_key").Should().Be("env:ES_API_KEY");
		main.Settings["backend"].Should().BeNull("the backend is not a setting of the connection");
	}

	[Test]
	public void The_older_clusters_section_is_an_alias_for_elasticsearch_connections()
	{
		var config = JudyConfig.Parse("clusters:\n  main: {url: 'env:ES_URL'}\n" + Targets, ".");

		config.Connections["main"].Backend.Should().Be("elasticsearch");
		config.Connections["main"].Get("url").Should().Be("env:ES_URL");
	}

	[Test]
	public void A_connection_in_both_sections_is_refused()
	{
		var act = () => JudyConfig.Parse("connections:\n  main: {backend: elasticsearch, url: a}\nclusters:\n  main: {url: b}\n", ".");

		act.Should().Throw<FormatException>().WithMessage("*'main'*both connections and clusters*");
	}

	[Test]
	public void A_connection_without_a_backend_is_refused()
	{
		var act = () => JudyConfig.Parse("connections:\n  main: {url: a}\n", ".");

		act.Should().Throw<FormatException>().WithMessage("connections.main has no backend; use one of elasticsearch, turbopuffer.");
	}

	[Test]
	public void An_unknown_backend_is_refused()
	{
		var act = () => JudyConfig.Parse("connections:\n  main: {backend: solr, url: a}\n", ".");

		act.Should().Throw<FormatException>().WithMessage("*'solr' is not known; use one of elasticsearch, turbopuffer.");
	}

	[Test]
	public void An_elasticsearch_connection_needs_a_url()
	{
		var act = () => JudyConfig.Parse("connections:\n  main: {backend: elasticsearch}\n", ".");
		var older = () => JudyConfig.Parse("clusters:\n  main: {}\n", ".");

		act.Should().Throw<FormatException>().WithMessage("connections.main has no url.");
		older.Should().Throw<FormatException>().WithMessage("clusters.main has no url.");
	}

	[Test]
	public void A_target_finds_its_connection_by_either_key()
	{
		var config = JudyConfig.Parse("connections:\n  main: {backend: elasticsearch, url: a}\n" + Targets, ".");

		config.Connection("main", "x").Name.Should().Be("main");
		var missing = () => config.Connection("other", "targets.t.dsl");
		missing.Should().Throw<FormatException>().WithMessage("*'other'*not defined*");
	}

	[Test]
	[Arguments("dsl", "elasticsearch")]
	[Arguments("esql", "elasticsearch")]
	[Arguments("builder", "elasticsearch")]
	public void A_kind_belongs_to_one_backend(string kind, string backend) => BackendRegistry.ForKind(kind)!.Name.Should().Be(backend);

	[Test]
	[Arguments("http")]
	[Arguments("run")]
	public void The_kinds_that_need_no_connection_have_no_backend(string kind) => BackendRegistry.ForKind(kind).Should().BeNull();

	[Test]
	public void A_target_needs_exactly_one_known_kind()
	{
		var act = () => JudyConfig.Parse("targets:\n  t: {solr: {}}\n", ".");

		act.Should().Throw<FormatException>().WithMessage("*needs exactly one of dsl, esql, builder, tpuf, http or run.");
	}

	[Test]
	[Arguments("connection")]
	[Arguments("cluster")]
	public async Task A_dsl_target_reaches_its_connection_by_either_key(string key)
	{
		var dir = Directory.CreateTempSubdirectory().FullName;
		await File.WriteAllTextAsync(Path.Combine(dir, "q.json"), """{"query":{"match":{"t":"{{query}}"}}}""");
		var config = JudyConfig.Parse(
			$"connections:\n  main: {{backend: elasticsearch, url: 'http://localhost:9200'}}\ntargets:\n  t: {{dsl: {{{key}: main, index: docs, file: q.json}}}}\n",
			dir
		);

		await using var target = Factories.CreateTarget(config, config.Target("t"));

		target.Should().BeOfType<DslTarget>();
	}

	[Test]
	public void A_target_that_names_no_connection_is_told_which_exist()
	{
		var config = JudyConfig.Parse(
			"connections:\n  main: {backend: elasticsearch, url: 'http://localhost:9200'}\ntargets:\n  t: {esql: {query: 'FROM x'}}\n",
			"."
		);

		var act = () => Factories.CreateTarget(config, config.Target("t"));

		act.Should().Throw<FormatException>().WithMessage("*needs a connection; set connection: to one of main.");
	}
}
