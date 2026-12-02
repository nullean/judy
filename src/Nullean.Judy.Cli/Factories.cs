using System.Text.Json.Nodes;
using Nullean.Judy.Configuration;
using Nullean.Judy.Elasticsearch;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;
using Nullean.Judy.Targets;
using Nullean.Judy.Trec;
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
				return new BuilderTarget(
					target.Name,
					Cluster(config, s, what),
					s["index"].AsString($"{what}.index"),
					config.Docs,
					command,
					cwd is null ? config.BaseDirectory : config.ResolvePath(cwd),
					seconds is null ? null : TimeSpan.FromSeconds(seconds.Value)
				);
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
		var name = settings["cluster"].AsString($"{what}.cluster");
		return CreateClient(config.Cluster(name, what), $"clusters.{name}");
	}

	/// <summary>Creates a client for a configured cluster, resolving its credentials.</summary>
	public static EsClient CreateClient(ClusterConfig cluster, string what) =>
		new(
			new HttpClient { Timeout = TimeSpan.FromSeconds(60) },
			ConfigValue.Require(cluster.Url, $"{what}.url"),
			ConfigValue.Resolve(cluster.ApiKey, $"{what}.api_key"),
			ConfigValue.Resolve(cluster.Username, $"{what}.username"),
			ConfigValue.Resolve(cluster.Password, $"{what}.password")
		);

	/// <summary>Creates the LLM judge from the configuration, with optional overrides from the command line.</summary>
	/// <exception cref="FormatException">The judge is not configured or lacks a credential or model.</exception>
	public static LlmJudge CreateJudge(JudyConfig config, string? provider, string? model)
	{
		var j = config.Judge ?? new JudgeConfig(
			provider ?? throw new FormatException("No judge is configured. Add a judge: section to judy.yaml, or pass --provider."),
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
				return new LlmJudge(
					new AnthropicChat(
						new HttpClient { Timeout = TimeSpan.FromMinutes(5) },
						ConfigValue.Require(j.ApiKey ?? "env:ANTHROPIC_API_KEY", "judge.api_key"),
						modelName ?? "claude-haiku-5-5",
						j.BaseUrl ?? "https://api.anthropic.com",
						j.Effort
					),
					j.BatchSize
				);
			case "openai":
				return new LlmJudge(
					new OpenAiChat(
						new HttpClient { Timeout = TimeSpan.FromMinutes(5) },
						ConfigValue.Resolve(j.ApiKey, "judge.api_key"),
						modelName ?? throw new FormatException("judge.model is required for an OpenAI-compatible endpoint."),
						j.BaseUrl ?? "https://api.openai.com/v1"
					),
					j.BatchSize
				);
			case "eis":
				var inference = j.InferenceId ??
					throw new FormatException("judge.inference_id is required for eis, for example .anthropic-claude-4.5-haiku-chat_completion.");
				return new LlmJudge(
					new EisChat(CreateClient(config.Cluster(j.Cluster, "judge"), $"clusters.{j.Cluster}"), inference, modelName ?? inference),
					j.BatchSize
				);
			default:
				throw new FormatException($"Unknown judge provider '{kind}'; use anthropic, openai or eis.");
		}
	}

	private static string Need(YamlMap map, string key, string what) => map[key].AsString($"{what}.{key}") ?? throw new FormatException($"{what} needs {key}.");
}
