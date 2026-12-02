using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Nullean.Judy.Running;

namespace Nullean.Judy.Targets;

/// <summary>
/// Fills <c>{{query}}</c>, <c>{{size}}</c> and <c>{{params.name}}</c> placeholders in a JSON template. Substitution works on
/// the parsed tree, never on text, so a query containing quotes or braces cannot change the shape of the request. A string
/// that is exactly one placeholder takes the value's own type (a number, a boolean, a string); a placeholder inside longer
/// text is interpolated as text.
/// </summary>
public static partial class JsonTemplate
{
	/// <summary>Returns a copy of <paramref name="template"/> with every placeholder filled.</summary>
	/// <exception cref="FormatException">A placeholder names a parameter the target does not define.</exception>
	public static JsonNode Render(JsonNode template, SearchRequest request)
	{
		var copy = template.DeepClone();
		var replaced = Replace(copy, request);
		return replaced ?? copy;
	}

	/// <summary>Fills placeholders in plain text, as in a URL; each value is escaped with <paramref name="escape"/>.</summary>
	public static string RenderText(string template, SearchRequest request, Func<string, string> escape) =>
		Placeholder().Replace(template, m => escape(Resolve(m.Groups[1].Value, request).Text));

	private static JsonNode? Replace(JsonNode? node, SearchRequest request)
	{
		switch (node)
		{
			case JsonObject obj:
				foreach (var key in obj.Select(p => p.Key).ToList())
				{
					if (obj[key] is { } child && Replace(child, request) is { } replacement)
						obj[key] = replacement;
				}

				return null;
			case JsonArray array:
				for (var i = 0; i < array.Count; i++)
				{
					if (array[i] is { } child && Replace(child, request) is { } replacement)
						array[i] = replacement;
				}

				return null;
			case JsonValue value when value.TryGetValue<string>(out var text) && text.Contains("{{", StringComparison.Ordinal):
				var whole = Placeholder().Match(text);
				if (whole.Success && whole.Length == text.Length)
					return Resolve(whole.Groups[1].Value, request).Node;
				return JsonValue.Create(Placeholder().Replace(text, m => Resolve(m.Groups[1].Value, request).Text));
			default:
				return null;
		}
	}

	private static (JsonNode? Node, string Text) Resolve(string name, SearchRequest request)
	{
		switch (name.Trim())
		{
			case "query":
				return (JsonValue.Create(request.Query), request.Query);
			case "size":
				return (JsonValue.Create(request.Size), request.Size.ToString(CultureInfo.InvariantCulture));
			case var other when other.StartsWith("params.", StringComparison.Ordinal):
				var key = other["params.".Length..];
				if (!request.Params.TryGetValue(key, out var value))
					throw new FormatException($"The template uses {{{{params.{key}}}}}, but the target defines no parameter '{key}'.");
				return (Typed(value), value);
			default:
				throw new FormatException($"Unknown placeholder {{{{{name}}}}}; use query, size or params.<name>.");
		}
	}

	/// <summary>A parameter value as the JSON type it reads as: a boolean, a number or a string.</summary>
	public static JsonNode? Typed(string value)
	{
		if (bool.TryParse(value, out var flag))
			return JsonValue.Create(flag);
		if (long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var whole))
			return JsonValue.Create(whole);
		if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
			return JsonValue.Create(number);
		return JsonValue.Create(value);
	}

	[GeneratedRegex(@"\{\{\s*([A-Za-z0-9_.]+)\s*\}\}")]
	private static partial Regex Placeholder();
}
