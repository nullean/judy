using Nullean.Judy.Model;
using Nullean.Judy.Targets;
using Nullean.Judy.Yaml;

namespace Nullean.Judy.Configuration;

/// <summary>An Elasticsearch cluster. Credentials are kept as written, usually <c>env:NAME</c>, and resolved when used.</summary>
/// <param name="Name">The name in the configuration.</param>
/// <param name="Url">The cluster URL.</param>
/// <param name="ApiKey">An API key, or null.</param>
/// <param name="Username">A user name for basic authentication, or null.</param>
/// <param name="Password">A password for basic authentication, or null.</param>
public sealed record ClusterConfig(string Name, string Url, string? ApiKey, string? Username, string? Password);

/// <summary>A search target as configured: its kind, its settings and its tuning parameters.</summary>
/// <param name="Name">The name.</param>
/// <param name="Kind">One of <c>dsl</c>, <c>esql</c>, <c>builder</c>, <c>http</c> or <c>run</c>.</param>
/// <param name="Settings">The mapping under the kind.</param>
/// <param name="Params">Tuning parameters passed to templates and builders.</param>
public sealed record TargetConfig(string Name, string Kind, YamlMap Settings, IReadOnlyDictionary<string, string> Params)
{
	/// <summary>The values <c>judy tune</c> may try for each parameter, from <c>knobs:</c> under the target. Empty when the target declares none.</summary>
	public IReadOnlyDictionary<string, IReadOnlyList<string>> Knobs { get; init; } = new Dictionary<string, IReadOnlyList<string>>();
}

/// <summary>The LLM judge as configured.</summary>
/// <param name="Provider"><c>anthropic</c>, <c>openai</c> or <c>eis</c>.</param>
/// <param name="Model">The model, or for EIS the model name recorded with labels.</param>
/// <param name="BaseUrl">The API base URL, for OpenAI-compatible endpoints and proxies.</param>
/// <param name="ApiKey">The API key, usually <c>env:NAME</c>.</param>
/// <param name="Cluster">For EIS, the cluster that hosts the inference endpoint.</param>
/// <param name="InferenceId">For EIS, the inference endpoint id.</param>
/// <param name="Effort">An optional <c>effort</c> level for Anthropic models that accept one.</param>
/// <param name="BatchSize">Documents graded per model call.</param>
public sealed record JudgeConfig(
	string Provider,
	string? Model,
	string? BaseUrl,
	string? ApiKey,
	string? Cluster,
	string? InferenceId,
	string? Effort,
	int BatchSize
);

/// <summary>The contents of <c>judy.yaml</c>.</summary>
public sealed class JudyConfig
{
	/// <summary>The folder relative file paths in the configuration resolve against.</summary>
	public required string BaseDirectory { get; init; }

	/// <summary>The clusters by name.</summary>
	public required IReadOnlyDictionary<string, ClusterConfig> Clusters { get; init; }

	/// <summary>The targets by name.</summary>
	public required IReadOnlyDictionary<string, TargetConfig> Targets { get; init; }

	/// <summary>How documents are read from results.</summary>
	public required DocFields Docs { get; init; }

	/// <summary>How ids are normalised on both sides.</summary>
	public required IdNormalizer Normalizer { get; init; }

	/// <summary>The LLM judge, if configured.</summary>
	public JudgeConfig? Judge { get; init; }

	/// <summary>The LLM that grades recorded answers (<c>grade:</c>), if configured. <c>judy grade</c> falls back to <see cref="Judge"/> without it, so the grader can differ from the judge.</summary>
	public JudgeConfig? Grade { get; init; }

	/// <summary>Fields that hold semantic_text or vectors, from <c>modes.semantic_fields</c>.</summary>
	public IReadOnlySet<string> SemanticFields { get; init; } = new HashSet<string>();

	/// <summary>Resolves a path from the configuration against its folder.</summary>
	public string ResolvePath(string path) => Path.IsPathRooted(path) ? path : Path.GetFullPath(Path.Combine(BaseDirectory, path));

	/// <summary>Reads the configuration from a file.</summary>
	/// <exception cref="FormatException">The file is not a valid configuration; the message names the file and line.</exception>
	public static JudyConfig Load(string path)
	{
		try
		{
			return Parse(File.ReadAllText(path), Path.GetDirectoryName(Path.GetFullPath(path)) ?? ".");
		}
		catch (FormatException e)
		{
			throw new FormatException($"{path}: {e.Message}", e);
		}
	}

	/// <summary>Reads the configuration from YAML text.</summary>
	public static JudyConfig Parse(string yaml, string baseDirectory)
	{
		var root = YamlText.Parse(yaml).AsMap("The configuration") ?? new YamlMap();

		Dictionary<string, ClusterConfig> clusters = [];
		foreach (var (name, node) in root["clusters"].AsMap("clusters")?.Entries ?? [])
		{
			var map = node.AsMap($"clusters.{name}") ?? throw new FormatException($"clusters.{name} is empty.");
			clusters[name] = new ClusterConfig(
				name,
				map["url"].AsString($"clusters.{name}.url") ?? throw new FormatException($"clusters.{name} has no url."),
				map["api_key"].AsString($"clusters.{name}.api_key"),
				map["username"].AsString($"clusters.{name}.username"),
				map["password"].AsString($"clusters.{name}.password")
			);
		}

		Dictionary<string, TargetConfig> targets = [];
		foreach (var (name, node) in root["targets"].AsMap("targets")?.Entries ?? [])
		{
			var map = node.AsMap($"targets.{name}") ?? throw new FormatException($"targets.{name} is empty.");
			var kinds = map.Entries.Where(e => e.Key is "dsl" or "esql" or "builder" or "http" or "run").ToList();
			if (kinds.Count != 1)
				throw new FormatException($"targets.{name} (line {map.Line}) needs exactly one of dsl, esql, builder, http or run.");
			Dictionary<string, string> parameters = [];
			foreach (var (key, value) in map["params"].AsMap($"targets.{name}.params")?.Entries ?? [])
				parameters[key] = value.AsString($"targets.{name}.params.{key}") ?? "";
			Dictionary<string, IReadOnlyList<string>> knobs = [];
			foreach (var (key, value) in map["knobs"].AsMap($"targets.{name}.knobs")?.Entries ?? [])
				knobs[key] = value.AsStringList($"targets.{name}.knobs.{key}");
			targets[name] = new TargetConfig(name, kinds[0].Key, kinds[0].Value.AsMap($"targets.{name}.{kinds[0].Key}") ?? new YamlMap(), parameters)
			{
				Knobs = knobs,
			};
		}

		var docs = root["docs"].AsMap("docs");
		var fields = new DocFields(
			docs?["id"].AsString("docs.id") ?? "_id",
			docs?["title"].AsString("docs.title"),
			docs?["text"].AsStringList("docs.text") ?? []
		);

		var judge = ReadJudge(root["judge"], "judge");
		var grade = ReadJudge(root["grade"], "grade");

		return new JudyConfig
		{
			BaseDirectory = baseDirectory,
			Clusters = clusters,
			Targets = targets,
			Docs = fields,
			Normalizer = new IdNormalizer(docs?["normalize"].AsStringList("docs.normalize") ?? []),
			Judge = judge,
			Grade = grade,
			SemanticFields = root["modes"].AsMap("modes")?["semantic_fields"].AsStringList("modes.semantic_fields").ToHashSet(StringComparer.Ordinal) ?? [],
		};
	}

	/// <summary>The target for a spec of the form <c>name</c> or <c>name:key=value,key2=value2</c>, with the overrides applied to its parameters.</summary>
	/// <exception cref="FormatException">The target is not defined, or an override is malformed.</exception>
	public TargetConfig Target(string spec)
	{
		var colon = spec.IndexOf(':', StringComparison.Ordinal);
		var name = colon < 0 ? spec : spec[..colon];
		if (!Targets.TryGetValue(name, out var target))
			throw new FormatException($"No target '{name}'. Defined: {(Targets.Count == 0 ? "none" : string.Join(", ", Targets.Keys))}.");
		if (colon < 0)
			return target;
		var merged = target.Params.ToDictionary(p => p.Key, p => p.Value);
		foreach (var pair in spec[(colon + 1)..].Split(',', StringSplitOptions.RemoveEmptyEntries))
		{
			var eq = pair.IndexOf('=', StringComparison.Ordinal);
			if (eq <= 0)
				throw new FormatException($"'{pair}' in '{spec}' is not key=value.");
			merged[pair[..eq]] = pair[(eq + 1)..];
		}

		return target with { Name = spec, Params = merged };
	}

	/// <summary>The cluster with this name.</summary>
	/// <exception cref="FormatException">The cluster is not defined.</exception>
	public ClusterConfig Cluster(string? name, string what)
	{
		if (name is null)
			throw new FormatException($"{what} needs a cluster; set cluster: to one of {string.Join(", ", Clusters.Keys)}.");
		return Clusters.TryGetValue(name, out var cluster)
			? cluster
			: throw new FormatException($"{what} names the cluster '{name}', which is not defined under clusters.");
	}

	private static JudgeConfig? ReadJudge(YamlNode? node, string section)
	{
		if (node.AsMap(section) is not { } j)
			return null;
		var provider = j["provider"].AsString($"{section}.provider") ?? throw new FormatException($"{section}.provider is required: anthropic, openai or eis.");
		if (provider is not ("anthropic" or "openai" or "eis"))
			throw new FormatException($"{section}.provider '{provider}' must be anthropic, openai or eis.");
		return new JudgeConfig(
			provider,
			j["model"].AsString($"{section}.model"),
			j["base_url"].AsString($"{section}.base_url"),
			j["api_key"].AsString($"{section}.api_key"),
			j["cluster"].AsString($"{section}.cluster"),
			j["inference_id"].AsString($"{section}.inference_id"),
			j["effort"].AsString($"{section}.effort"),
			j["batch_size"].AsInt($"{section}.batch_size") ?? 5
		);
	}
}

/// <summary>Resolves configuration values: <c>env:NAME</c> reads an environment variable, anything else is literal.</summary>
public static class ConfigValue
{
	/// <summary>Resolves a value; null stays null.</summary>
	/// <exception cref="FormatException">The environment variable is not set. The message names the variable and where it was referenced, never a value.</exception>
	public static string? Resolve(string? raw, string what)
	{
		if (raw is null || !raw.StartsWith("env:", StringComparison.Ordinal))
			return raw;
		var name = raw["env:".Length..];
		var value = Environment.GetEnvironmentVariable(name);
		return string.IsNullOrEmpty(value) ? throw new FormatException($"{what} reads the environment variable {name}, which is not set.") : value;
	}

	/// <summary>Resolves a value that must be present.</summary>
	public static string Require(string? raw, string what) => Resolve(raw, what) ?? throw new FormatException($"{what} is required.");
}
