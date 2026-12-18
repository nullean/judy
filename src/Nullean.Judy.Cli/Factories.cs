using System.Text.Json.Nodes;
using Nullean.Judy.Backends;
using Nullean.Judy.Configuration;
using Nullean.Judy.Elasticsearch;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;
using Nullean.Judy.Trec;
using Nullean.Judy.Turbopuffer;
using Nullean.Judy.Yaml;

namespace Nullean.Judy.Cli;

/// <summary>Builds search targets and the LLM judge from the configuration.</summary>
internal static class Factories
{
	/// <summary>Creates the target a configuration entry describes.</summary>
	/// <exception cref="FormatException">The entry is incomplete or names something that is not defined.</exception>
	public static ISearchTarget CreateTarget(JudyConfig config, TargetConfig target)
	{
		var s = target.Settings;
		var what = $"targets.{target.Name.Split(':')[0]}.{target.Kind}";
		switch (target.Kind)
		{
			case "dsl":
				var body = JsonNode.Parse(File.ReadAllText(config.ResolvePath(Need(s, "file", what)))) ?? throw new FormatException($"{what}.file is empty.");
				return new DslTarget(target.Name, Cluster(config, s, what), Need(s, "index", what), body, config.Docs);
			case "esql":
				var text = s["query"].AsString($"{what}.query");
				var file = s["file"].AsString($"{what}.file");
				if ((text is null) == (file is null))
					throw new FormatException($"{what} needs exactly one of query (inline) or file.");
				return new EsqlTarget(target.Name, Cluster(config, s, what), text ?? File.ReadAllText(config.ResolvePath(file!)), config.Docs);
			case "builder":
				var command = s["command"].AsStringList($"{what}.command");
				if (command.Count == 0)
					throw new FormatException($"{what}.command is required: the program and its arguments, as a list.");
				var cwd = s["cwd"].AsString($"{what}.cwd");
				var seconds = s["timeout_seconds"].AsInt($"{what}.timeout_seconds");
				var lifetime = s["lifetime"].AsString($"{what}.lifetime") ?? "query";
				if (lifetime is not ("process" or "query"))
					throw new FormatException(
						$"{what}.lifetime must be query (the command is started for each query, the default) or process (one long-lived command that reads a line per query)."
					);
				return new BuilderTarget(
					target.Name,
					Cluster(config, s, what),
					s["index"].AsString($"{what}.index"),
					config.Docs,
					command,
					cwd is null ? config.BaseDirectory : config.ResolvePath(cwd),
					seconds is null ? null : TimeSpan.FromSeconds(seconds.Value),
					lifetime == "process"
				);
			case "tpuf":
				var tpufBody = JsonNode.Parse(File.ReadAllText(config.ResolvePath(Need(s, "file", what)))) ??
					throw new FormatException($"{what}.file is empty.");
				return new TpufTarget(target.Name, TpufConnection(config, s, what), Need(s, "namespace", what), tpufBody, config.Docs);
			case "http":
				return CreateHttp(config, target, s, what);
			case "run":
				return RunFileTarget.Load(target.Name, config.ResolvePath(Need(s, "file", what)));
			default:
				throw new FormatException($"Unknown target kind '{target.Kind}'.");
		}
	}

	private static HttpTarget CreateHttp(JudyConfig config, TargetConfig target, YamlMap s, string what)
	{
		Dictionary<string, string> headers = [];
		foreach (var (key, value) in s["headers"].AsMap($"{what}.headers")?.Entries ?? [])
			headers[key] = ConfigValue.Require(value.AsString($"{what}.headers.{key}"), $"{what}.headers.{key}");
		JsonNode? body = null;
		if (s["body_file"].AsString($"{what}.body_file") is { } bodyFile)
			body = JsonNode.Parse(File.ReadAllText(config.ResolvePath(bodyFile)));
		var fields = new DocFields(
			s["id"].AsString($"{what}.id") ?? config.Docs.Id,
			s["title"].AsString($"{what}.title") ?? config.Docs.Title,
			s["text"] is { } t ? t.AsStringList($"{what}.text") : config.Docs.Text
		);
		var options = new HttpTargetOptions(
			Need(s, "url", what),
			s["method"].AsString($"{what}.method")?.ToUpperInvariant() ?? (body is null ? "GET" : "POST"),
			headers,
			body,
			s["hits"].AsString($"{what}.hits") ?? "$",
			fields,
			s["score"].AsString($"{what}.score")
		);
		return new HttpTarget(target.Name, options, new HttpClient { Timeout = TimeSpan.FromSeconds(60) });
	}

	private static EsClient Cluster(JudyConfig config, YamlMap settings, string what)
	{
		var name = settings["connection"].AsString($"{what}.connection") ?? settings["cluster"].AsString($"{what}.cluster");
		return CreateClient(config.Connection(name, what), $"connections.{name}");
	}

	private static TpufClient TpufConnection(JudyConfig config, YamlMap settings, string what)
	{
		var name = settings["connection"].AsString($"{what}.connection");
		return CreateTpufClient(config.Connection(name, what), $"connections.{name}");
	}

	/// <summary>Creates a client for a configured Turbopuffer connection, resolving its credentials.</summary>
	/// <exception cref="FormatException">The connection is not a Turbopuffer one, or the key or region is missing.</exception>
	public static TpufClient CreateTpufClient(ConnectionConfig connection, string what, TimeSpan? timeout = null)
	{
		if (connection.Backend != BackendRegistry.Turbopuffer)
			throw new FormatException($"{what} is a {connection.Backend} connection, and this needs a turbopuffer one.");
		var url = ConfigValue.Resolve(connection.Get("url"), $"{what}.url") ?? TpufClient.BaseUrlFor(
			ConfigValue.Require(connection.Get("region"), $"{what}.region")
		);
		return new TpufClient(url, ConfigValue.Require(connection.Get("api_key") ?? "env:TURBOPUFFER_API_KEY", $"{what}.api_key"), timeout);
	}

	/// <summary>Creates a client for a configured Elasticsearch connection, resolving its credentials.</summary>
	/// <exception cref="FormatException">The connection is not an Elasticsearch one, or a credential is missing.</exception>
	public static EsClient CreateClient(ConnectionConfig connection, string what, TimeSpan? timeout = null)
	{
		if (connection.Backend != BackendRegistry.Elasticsearch)
			throw new FormatException($"{what} is a {connection.Backend} connection, and this needs an Elasticsearch one.");
		return new EsClient(
			ConfigValue.Require(connection.Get("url"), $"{what}.url"),
			ConfigValue.Resolve(connection.Get("api_key"), $"{what}.api_key"),
			ConfigValue.Resolve(connection.Get("username"), $"{what}.username"),
			ConfigValue.Resolve(connection.Get("password"), $"{what}.password"),
			timeout
		);
	}

	/// <summary>Creates the LLM judge from the configuration, with optional overrides from the command line.</summary>
	/// <exception cref="FormatException">The judge is not configured or lacks a credential or model.</exception>
	public static LlmJudge CreateJudge(JudyConfig config, string? provider, string? model) =>
		new(CreateChat(config, provider, model, 2048), config.Judge?.BatchSize ?? 5);

	/// <summary>Creates the chat client behind the judge, diagnose and suggest, with room for a long answer when asked.</summary>
	/// <exception cref="FormatException">No judge is configured, or it lacks a credential or model.</exception>
	public static IChatClient CreateChat(JudyConfig config, string? provider, string? model, int maxTokens) =>
		CreateChat(config, config.Judge, "judge", provider, model, maxTokens);

	/// <summary>Creates the chat client that grades recorded answers: the <c>grade:</c> section, or the <c>judge:</c> section without one.</summary>
	/// <exception cref="FormatException">Neither section is configured and no provider was given, or the section lacks a credential or model.</exception>
	public static IChatClient CreateGrader(JudyConfig config, string? provider, string? model) =>
		config.Grade is null
			? CreateChat(config, config.Judge, "judge", provider, model, 2048)
			: CreateChat(config, config.Grade, "grade", provider, model, 2048);

	private static IChatClient CreateChat(JudyConfig config, JudgeConfig? section, string name, string? provider, string? model, int maxTokens)
	{
		var j = section ?? new JudgeConfig(
			provider ?? throw new FormatException($"No {name} is configured. Add a {name}: section to judy.yaml, or pass --provider."),
			model,
			null,
			null,
			null,
			null,
			null,
			5
		);
		var kind = provider ?? j.Provider;
		var modelName = model ?? j.Model;
		switch (kind)
		{
			case "anthropic":
				return new AnthropicChat(
					new HttpClient { Timeout = TimeSpan.FromMinutes(5) },
					ConfigValue.Require(j.ApiKey ?? "env:ANTHROPIC_API_KEY", $"{name}.api_key"),
					modelName ?? "claude-haiku-5-5",
					j.BaseUrl ?? "https://api.anthropic.com",
					j.Effort,
					maxTokens
				);
			case "openai":
				return new OpenAiChat(
					new HttpClient { Timeout = TimeSpan.FromMinutes(5) },
					ConfigValue.Resolve(j.ApiKey, $"{name}.api_key"),
					modelName ?? throw new FormatException($"{name}.model is required for an OpenAI-compatible endpoint."),
					j.BaseUrl ?? "https://api.openai.com/v1",
					maxTokens
				);
			case "eis":
				var inference = j.InferenceId ??
					throw new FormatException($"{name}.inference_id is required for eis, for example .anthropic-claude-4.5-haiku-chat_completion.");
				return new EisChat(CreateClient(config.Connection(j.Cluster, name), $"connections.{j.Cluster}"), inference, modelName ?? inference, maxTokens);
			default:
				throw new FormatException($"Unknown {name} provider '{kind}'; use anthropic, openai or eis.");
		}
	}

	/// <summary>The query template of a dsl or esql target as text, or null for other kinds.</summary>
	public static string? TemplateOf(JudyConfig config, TargetConfig target)
	{
		var s = target.Settings;
		var what = $"targets.{target.Name.Split(':')[0]}.{target.Kind}";
		return target.Kind switch
		{
			"dsl" => File.ReadAllText(config.ResolvePath(Need(s, "file", what))),
			"esql" =>
				s["query"].AsString($"{what}.query") ?? (s["file"].AsString($"{what}.file") is { } file ? File.ReadAllText(config.ResolvePath(file)) : null),
			"tpuf" => File.ReadAllText(config.ResolvePath(Need(s, "file", what))),
			_ => null,
		};
	}

	/// <summary>Creates a dsl, esql or tpuf target like <paramref name="target"/> but with another template.</summary>
	/// <exception cref="FormatException">The target has no template to replace.</exception>
	public static ISearchTarget CreateWithTemplate(JudyConfig config, TargetConfig target, string name, string template)
	{
		var s = target.Settings;
		var what = $"targets.{target.Name.Split(':')[0]}.{target.Kind}";
		return target.Kind switch
		{
			"dsl" =>
				new DslTarget(
					name,
					Cluster(config, s, what),
					Need(s, "index", what),
					JsonNode.Parse(template) ?? throw new FormatException("The variant is empty."),
					config.Docs
				),
			"esql" => new EsqlTarget(name, Cluster(config, s, what), template, config.Docs),
			"tpuf" =>
				new TpufTarget(
					name,
					TpufConnection(config, s, what),
					Need(s, "namespace", what),
					JsonNode.Parse(template) ?? throw new FormatException("The variant is empty."),
					config.Docs
				),
			_ => throw new FormatException($"suggest works on dsl, esql, tpuf and builder targets; {target.Name} is {target.Kind}."),
		};
	}

	private static string Need(YamlMap map, string key, string what) => map[key].AsString($"{what}.{key}") ?? throw new FormatException($"{what} needs {key}.");
}
