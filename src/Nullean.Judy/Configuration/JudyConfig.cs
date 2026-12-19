using Nullean.Judy.Backends;
using Nullean.Judy.Model;
using Nullean.Judy.Targets;
using Nullean.Judy.Yaml;

namespace Nullean.Judy.Configuration;

/// <summary>
/// A connection to a search backend. The settings are kept as written; credentials are usually <c>env:NAME</c> and resolved when used.
/// For Elasticsearch they are <c>url</c>, <c>api_key</c>, <c>username</c> and <c>password</c>.
/// </summary>
/// <param name="Name">The name in the configuration.</param>
/// <param name="Backend">The backend, such as <c>elasticsearch</c>.</param>
/// <param name="Settings">The mapping under the name, without the <c>backend</c> key.</param>
public sealed record ConnectionConfig(string Name, string Backend, YamlMap Settings)
{
	/// <summary>A setting as text, or null when it is absent.</summary>
	/// <exception cref="FormatException">The setting is not a plain value.</exception>
	public string? Get(string key) => Settings[key].AsString($"connections.{Name}.{key}");
}

/// <summary>A search target as configured: its kind, its settings and its tuning parameters.</summary>
/// <param name="Name">The name.</param>
/// <param name="Kind">One of <c>dsl</c>, <c>esql</c>, <c>builder</c>, <c>tpuf</c>, <c>http</c> or <c>run</c>.</param>
/// <param name="Settings">The mapping under the kind.</param>
/// <param name="Params">Tuning parameters passed to templates and builders.</param>
public sealed record TargetConfig(string Name, string Kind, YamlMap Settings, IReadOnlyDictionary<string, string> Params)
{
	/// <summary>The values <c>judy tune</c> may try for each parameter, from <c>knobs:</c> under the target. Empty when the target declares none.</summary>
	public IReadOnlyDictionary<string, IReadOnlyList<string>> Knobs { get; init; } = new Dictionary<string, IReadOnlyList<string>>();

	/// <summary>
	/// The values <c>judy tune --schema</c> may try for each index setting, from <c>schema_knobs:</c> under the target. A key is
	/// <c>attribute.setting</c>, such as <c>product_name.stemming</c>. Empty when the target declares none.
	/// </summary>
	public IReadOnlyDictionary<string, IReadOnlyList<string>> SchemaKnobs { get; init; } = new Dictionary<string, IReadOnlyList<string>>();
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

	/// <summary>The connections by name, from <c>connections:</c> and the older <c>clusters:</c>.</summary>
	public required IReadOnlyDictionary<string, ConnectionConfig> Connections { get; init; }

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

		var connections = ReadConnections(root);

		Dictionary<string, TargetConfig> targets = [];
		foreach (var (name, node) in root["targets"].AsMap("targets")?.Entries ?? [])
		{
			var map = node.AsMap($"targets.{name}") ?? throw new FormatException($"targets.{name} is empty.");
			var kinds = map.Entries.Where(e => BackendRegistry.Kinds.Contains(e.Key)).ToList();
			if (kinds.Count != 1)
				throw new FormatException($"targets.{name} (line {map.Line}) needs exactly one of {BackendRegistry.KindList()}.");
			Dictionary<string, string> parameters = [];
			foreach (var (key, value) in map["params"].AsMap($"targets.{name}.params")?.Entries ?? [])
				parameters[key] = value.AsString($"targets.{name}.params.{key}") ?? "";
			Dictionary<string, IReadOnlyList<string>> knobs = [];
			foreach (var (key, value) in map["knobs"].AsMap($"targets.{name}.knobs")?.Entries ?? [])
				knobs[key] = value.AsStringList($"targets.{name}.knobs.{key}");
			Dictionary<string, IReadOnlyList<string>> schemaKnobs = [];
			foreach (var (key, value) in map["schema_knobs"].AsMap($"targets.{name}.schema_knobs")?.Entries ?? [])
			{
				var dot = key.LastIndexOf('.');
				if (dot <= 0 || dot == key.Length - 1)
					throw new FormatException($"targets.{name}.schema_knobs.{key} must be named attribute.setting, such as product_name.stemming.");
				schemaKnobs[key] = value.AsStringList($"targets.{name}.schema_knobs.{key}");
			}

			targets[name] = new TargetConfig(name, kinds[0].Key, kinds[0].Value.AsMap($"targets.{name}.{kinds[0].Key}") ?? new YamlMap(), parameters)
			{
				Knobs = knobs,
				SchemaKnobs = schemaKnobs,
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
			Connections = connections,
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

	/// <summary>The connection with this name.</summary>
	/// <param name="name">The name, or null when the setting that names it is missing.</param>
	/// <param name="what">Where the name was read, for the message.</param>
	/// <exception cref="FormatException">The connection is not defined.</exception>
	public ConnectionConfig Connection(string? name, string what)
	{
		if (name is null)
			throw new FormatException($"{what} needs a connection; set connection: to one of {string.Join(", ", Connections.Keys)}.");
		return Connections.TryGetValue(name, out var connection)
			? connection
			: throw new FormatException($"{what} names the connection '{name}', which is not defined under connections.");
	}

	/// <summary>Reads <c>connections:</c> and, as an alias for Elasticsearch, <c>clusters:</c>.</summary>
	private static Dictionary<string, ConnectionConfig> ReadConnections(YamlMap root)
	{
		Dictionary<string, ConnectionConfig> connections = [];
		foreach (var (name, node) in root["connections"].AsMap("connections")?.Entries ?? [])
		{
			var map = node.AsMap($"connections.{name}") ?? throw new FormatException($"connections.{name} is empty.");
			var backend = map["backend"].AsString($"connections.{name}.backend") ??
				throw new FormatException($"connections.{name} has no backend; use one of {string.Join(", ", BackendRegistry.All.Select(b => b.Name))}.");
			if (BackendRegistry.Named(backend) is null)
				throw new FormatException(
					$"connections.{name}.backend '{backend}' is not known; use one of {string.Join(", ", BackendRegistry.All.Select(b => b.Name))}."
				);
			connections[name] = Checked(new ConnectionConfig(name, backend, WithoutBackend(map)), $"connections.{name}");
		}

		foreach (var (name, node) in root["clusters"].AsMap("clusters")?.Entries ?? [])
		{
			var map = node.AsMap($"clusters.{name}") ?? throw new FormatException($"clusters.{name} is empty.");
			if (connections.ContainsKey(name))
				throw new FormatException(
					$"'{name}' is defined under both connections and clusters; clusters is the older name for Elasticsearch connections."
				);
			connections[name] = Checked(new ConnectionConfig(name, BackendRegistry.Elasticsearch, map), $"clusters.{name}");
		}

		return connections;
	}

	private static YamlMap WithoutBackend(YamlMap map)
	{
		var copy = new YamlMap { Line = map.Line };
		foreach (var (key, value) in map.Entries.Where(e => e.Key != "backend"))
			copy.Add(key, value);
		return copy;
	}

	/// <summary>Checks the settings every connection of a backend needs.</summary>
	private static ConnectionConfig Checked(ConnectionConfig connection, string section)
	{
		if (connection.Backend == BackendRegistry.Elasticsearch && connection.Settings["url"].AsString($"{section}.url") is null)
			throw new FormatException($"{section} has no url.");
		if (
			connection.Backend == BackendRegistry.Turbopuffer && connection.Settings["region"].AsString($"{section}.region") is null &&
			connection.Settings["url"].AsString($"{section}.url") is null
		)
			throw new FormatException($"{section} needs a region, such as gcp-us-central1, or a url.");
		return connection;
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
