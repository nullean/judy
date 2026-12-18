namespace Nullean.Judy.Backends;

/// <summary>A search engine judy can talk to: its name in <c>connections:</c> and the target kinds it owns.</summary>
/// <param name="Name">The value of <c>backend:</c> on a connection.</param>
/// <param name="Kinds">The target kinds that need a connection to this backend.</param>
public sealed record BackendInfo(string Name, IReadOnlyList<string> Kinds);

/// <summary>
/// The backends judy knows by name. Core holds only the names, so the configuration can check them; each backend package
/// creates its own targets.
/// </summary>
public static class BackendRegistry
{
	/// <summary>The <c>backend:</c> value for an Elasticsearch cluster.</summary>
	public const string Elasticsearch = "elasticsearch";

	/// <summary>The <c>backend:</c> value for a Turbopuffer region.</summary>
	public const string Turbopuffer = "turbopuffer";

	/// <summary>The backends, in the order their kinds are listed in messages.</summary>
	public static IReadOnlyList<BackendInfo> All { get; } = [new(Elasticsearch, ["dsl", "esql", "builder"]), new(Turbopuffer, ["tpuf"])];

	/// <summary>Kinds that need no connection: a black-box HTTP endpoint and a recorded run.</summary>
	public static IReadOnlyList<string> ConnectionFree { get; } = ["http", "run"];

	/// <summary>Every target kind, backend kinds first.</summary>
	public static IReadOnlyList<string> Kinds { get; } = [.. All.SelectMany(b => b.Kinds), .. ConnectionFree];

	/// <summary>The backend that owns a target kind, or null for a kind that needs no connection or does not exist.</summary>
	public static BackendInfo? ForKind(string kind) => All.FirstOrDefault(b => b.Kinds.Contains(kind));

	/// <summary>The backend with this name, or null.</summary>
	public static BackendInfo? Named(string name) => All.FirstOrDefault(b => b.Name == name);

	/// <summary>The kinds as a sentence fragment: <c>dsl, esql, builder, http or run</c>.</summary>
	public static string KindList() => string.Join(", ", Kinds.Take(Kinds.Count - 1)) + " or " + Kinds[^1];
}
