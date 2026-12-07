using System.Text.Json;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Cli;

/// <summary>Where <c>judy guide</c> is, as the person's own words and choices. It lives in <c>.judy/guide.yaml</c>.</summary>
/// <param name="Brief">What the search is for, as the person confirmed it. Steers the prompts, never the search request.</param>
/// <param name="Index">The index the person named.</param>
/// <param name="Mode">static (a Query DSL file judy sends) or builder (a command that builds the request).</param>
/// <param name="Judge">eis or anthropic.</param>
/// <param name="DocsAllowed">null before the person was asked, then yes or no: whether judy may ask the Elastic docs generic questions.</param>
internal sealed record GuideState(string? Brief = null, string? Index = null, string? Mode = null, string? Judge = null, bool? DocsAllowed = null)
{
	/// <summary>The file, relative to the project folder.</summary>
	public static string PathIn(string folder) => Path.Combine(folder, ".judy", "guide.yaml");

	/// <summary>Reads the state, or an empty one when the file is missing or unreadable. The files are checked each run, so a lost state costs a question, not the project.</summary>
	public static GuideState Load(string folder)
	{
		var path = PathIn(folder);
		if (!File.Exists(path))
			return new GuideState();
		Dictionary<string, string> values = [];
		foreach (var line in File.ReadAllLines(path))
		{
			var colon = line.IndexOf(':', StringComparison.Ordinal);
			if (colon <= 0 || line[0] == '#')
				continue;
			try
			{
				if (JsonNode.Parse(line[(colon + 1)..].Trim()) is JsonValue v && v.TryGetValue<string>(out var text))
					values[line[..colon]] = text;
			}
			catch (JsonException)
			{
				// a line that is not a quoted string is skipped
			}
		}

		return new GuideState(
			values.GetValueOrDefault("brief"),
			values.GetValueOrDefault("index"),
			values.GetValueOrDefault("mode"),
			values.GetValueOrDefault("judge"),
			values.GetValueOrDefault("docs") switch
			{
				"yes" => true,
				"no" => false,
				_ => null
			}
		);
	}

	/// <summary>Writes the state. Values are JSON strings, which are also valid YAML strings.</summary>
	public void Save(string folder)
	{
		var path = PathIn(folder);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		List<string> lines = ["# judy guide: your answers. Delete a line to be asked again. Safe to commit or ignore."];

		void Add(string key, string? value)
		{
			if (value is not null)
				lines.Add(key + ": " + JsonSerializer.Serialize(value, GuideJson.Default.String));
		}

		Add("index", Index);
		Add("mode", Mode);
		Add("judge", Judge);
		Add("docs", DocsAllowed is { } d ? (d ? "yes" : "no") : null);
		Add("brief", Brief);
		File.WriteAllText(path, string.Join('\n', lines) + "\n");
	}
}

[System.Text.Json.Serialization.JsonSerializable(typeof(string))]
internal sealed partial class GuideJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>The stage <c>judy guide</c> is at, read from the files and nothing else.</summary>
internal enum GuideStage
{
	/// <summary>No judy.yaml.</summary>
	SetUp,
	/// <summary>A configuration but no judgement set.</summary>
	Queries,
	/// <summary>A set whose queries have no rated page, or labels waiting for a person.</summary>
	Judge,
	/// <summary>Rated queries: measure, find misses, try changes.</summary>
	Improve,
}
