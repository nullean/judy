using System.Globalization;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Turbopuffer;

/// <summary>
/// Reads and writes the schema settings judy tunes. A setting is named <c>attribute.setting</c>. <c>filterable</c> sits on the attribute;
/// every other setting (<c>stemming</c>, <c>k1</c>, <c>b</c>, <c>language</c>, and so on) sits under its <c>full_text_search</c>.
/// </summary>
internal static class TpufSchemaSettings
{
	public static (string Attribute, string Setting) Split(string key)
	{
		var dot = key.LastIndexOf('.');
		if (dot <= 0 || dot == key.Length - 1)
			throw new FormatException($"'{key}' is not attribute.setting, such as product_name.stemming.");
		return (key[..dot], key[(dot + 1)..]);
	}

	/// <summary>The value of a setting in namespace metadata as text, or <c>off</c> when the attribute does not use it.</summary>
	public static string Current(JsonNode metadata, string key)
	{
		var (attribute, setting) = Split(key);
		var node = metadata["schema"]?[attribute] ?? throw new FormatException($"The namespace has no attribute '{attribute}'.");
		var holder = setting == "filterable" ? node : node["full_text_search"];
		return holder is JsonObject o ? Text(o[setting]) : setting == "filterable" ? Text(node["filterable"]) : "off";
	}

	/// <summary>The body of a schema change that sets these settings, keeping each attribute's type.</summary>
	public static JsonObject Patch(JsonNode metadata, IReadOnlyDictionary<string, string> settings)
	{
		var body = new JsonObject();
		foreach (var (key, value) in settings)
		{
			var (attribute, setting) = Split(key);
			var type = metadata["schema"]?[attribute]?["type"]?.GetValue<string>() ??
				throw new FormatException($"The namespace has no attribute '{attribute}'.");
			var entry = body[attribute] as JsonObject ?? (JsonObject)(body[attribute] = new JsonObject { ["type"] = type });
			if (setting == "filterable")
				entry["filterable"] = Scalar(value);
			else
			{
				var fts = entry["full_text_search"] as JsonObject ?? (JsonObject)(entry["full_text_search"] = new JsonObject());
				fts[setting] = Scalar(value);
			}
		}

		return body;
	}

	/// <summary>Whether two setting values are the same: numbers compare as numbers (<c>8</c> and <c>8.0</c>), anything else ignoring case.</summary>
	public static bool Same(string a, string b) =>
		double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out var x) && double.TryParse(
			b,
			NumberStyles.Float,
			CultureInfo.InvariantCulture,
			out var y
		) ? x == y : string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

	private static string Text(JsonNode? node) => node switch
	{
		null => "off",
		JsonValue v when v.TryGetValue<string>(out var s) => s,
		_ => node.ToJsonString(),
	};

	private static JsonValue Scalar(string value) =>
		bool.TryParse(value, out var b)
			? JsonValue.Create(b)
			: long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l)
				? JsonValue.Create(l)
				: double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? JsonValue.Create(d) : JsonValue.Create(value);

	/// <summary>
	/// Waits until a changed setting takes effect, which Turbopuffer does not report: the index status stays <c>up-to-date</c> while it rebuilds,
	/// and queries use the old settings until it ends. So this polls a fingerprint of some searches. It is settled once the fingerprint
	/// differs from <paramref name="before"/> and then repeats for <paramref name="stablePolls"/> polls. Returns a caution, or null when settled.
	/// </summary>
	public static async Task<string?> SettleAsync(
		Func<Task<string>> fingerprint,
		string before,
		TimeSpan interval,
		TimeSpan timeout,
		int stablePolls,
		Func<TimeSpan, CancellationToken, Task> delay,
		CancellationToken cancellationToken
	)
	{
		var waited = TimeSpan.Zero;
		var changed = false;
		string? last = null;
		var stable = 0;
		while (waited < timeout)
		{
			await delay(interval, cancellationToken).ConfigureAwait(false);
			waited += interval;
			var now = await fingerprint().ConfigureAwait(false);
			if (now != before)
				changed = true;
			if (!changed)
				continue;
			stable = now == last ? stable + 1 : 1;
			last = now;
			if (stable >= stablePolls)
				return null;
		}

		var seconds = (int)timeout.TotalSeconds;
		return changed
			? $"the results were still changing after {seconds}s, so this value was scored on a partly rebuilt index"
			: $"no probe search changed within {seconds}s: the setting may not affect these queries, or the index is not rebuilt yet, so this value may be scored on the old settings";
	}
}
