using System.Globalization;

namespace Nullean.Judy.Yaml;

/// <summary>A node of a parsed or hand-built YAML document: a mapping, a sequence or a scalar.</summary>
public abstract class YamlNode
{
	/// <summary>The 1-based line the node started on in the parsed text, or 0 for a node built in code.</summary>
	public int Line { get; init; }
}

/// <summary>A YAML mapping. Key order is preserved.</summary>
public sealed class YamlMap : YamlNode
{
	/// <summary>The entries in document order.</summary>
	public List<KeyValuePair<string, YamlNode>> Entries { get; } = [];

	/// <summary>The value for <paramref name="key"/>, or null when it is missing.</summary>
	public YamlNode? this[string key]
	{
		get
		{
			foreach (var entry in Entries)
			{
				if (entry.Key == key)
					return entry.Value;
			}

			return null;
		}
	}

	/// <summary>Adds an entry.</summary>
	public YamlMap Add(string key, YamlNode value)
	{
		Entries.Add(new(key, value));
		return this;
	}

	/// <summary>Adds a string entry.</summary>
	public YamlMap Add(string key, string value) => Add(key, YamlScalar.Of(value));

	/// <summary>Adds a number entry, rounded for stable files.</summary>
	public YamlMap Add(string key, double value) => Add(key, YamlScalar.Of(value));

	/// <summary>Adds an integer entry.</summary>
	public YamlMap Add(string key, int value) => Add(key, YamlScalar.Of(value));

	/// <summary>Adds a boolean entry.</summary>
	public YamlMap Add(string key, bool value) => Add(key, YamlScalar.Of(value));
}

/// <summary>A YAML sequence.</summary>
public sealed class YamlSeq : YamlNode
{
	/// <summary>The items in order.</summary>
	public List<YamlNode> Items { get; } = [];

	/// <summary>Adds an item.</summary>
	public YamlSeq Add(YamlNode item)
	{
		Items.Add(item);
		return this;
	}

	/// <summary>Adds a string item.</summary>
	public YamlSeq Add(string item) => Add(YamlScalar.Of(item));
}

/// <summary>A YAML scalar. Its text is kept as written; consumers read it as the type they expect.</summary>
public sealed class YamlScalar : YamlNode
{
	private YamlScalar(string value, bool isString)
	{
		Value = value;
		IsString = isString;
	}

	/// <summary>The scalar's text.</summary>
	public string Value { get; }

	/// <summary>True for a quoted or block scalar, or one built from a string: it is never a number or boolean.</summary>
	public bool IsString { get; }

	/// <summary>True for a plain empty scalar, <c>~</c> or <c>null</c>.</summary>
	public bool IsNull => !IsString && Value is "" or "~" or "null" or "Null" or "NULL";

	/// <summary>A string scalar.</summary>
	public static YamlScalar Of(string value) => new(value, true);

	/// <summary>A number scalar, rounded to four decimals.</summary>
	public static YamlScalar Of(double value) => new(Math.Round(value, 4).ToString("0.####", CultureInfo.InvariantCulture), false);

	/// <summary>An integer scalar.</summary>
	public static YamlScalar Of(int value) => new(value.ToString(CultureInfo.InvariantCulture), false);

	/// <summary>A boolean scalar.</summary>
	public static YamlScalar Of(bool value) => new(value ? "true" : "false", false);

	/// <summary>A scalar as the parser read it.</summary>
	internal static YamlScalar Parsed(string value, bool quoted, int line) => new(value, quoted) { Line = line };
}

/// <summary>Typed reads over <see cref="YamlNode"/>, each failing with the line of the offending node.</summary>
public static class YamlNodeExtensions
{
	/// <summary>The node as a mapping, or null if it is missing.</summary>
	/// <exception cref="FormatException">The node is not a mapping.</exception>
	public static YamlMap? AsMap(this YamlNode? node, string what) => node switch
	{
		null => null,
		YamlMap map => map,
		YamlScalar { IsNull: true } => null,
		_ => throw Wrong(node, what, "a mapping"),
	};

	/// <summary>The node as a sequence, or null if it is missing.</summary>
	/// <exception cref="FormatException">The node is not a sequence.</exception>
	public static YamlSeq? AsSeq(this YamlNode? node, string what) => node switch
	{
		null => null,
		YamlSeq seq => seq,
		YamlScalar { IsNull: true } => null,
		_ => throw Wrong(node, what, "a list"),
	};

	/// <summary>The node as a string, or null if it is missing or null.</summary>
	/// <exception cref="FormatException">The node is not a scalar.</exception>
	public static string? AsString(this YamlNode? node, string what) => node switch
	{
		null => null,
		YamlScalar { IsNull: true } => null,
		YamlScalar s => s.Value,
		_ => throw Wrong(node, what, "a value"),
	};

	/// <summary>The node as an integer, or null if it is missing or null.</summary>
	/// <exception cref="FormatException">The node is not an integer.</exception>
	public static int? AsInt(this YamlNode? node, string what)
	{
		var text = node.AsString(what);
		if (text is null)
			return null;
		return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : throw Wrong(node!, what, "an integer");
	}

	/// <summary>The node as a number, or null if it is missing or null.</summary>
	/// <exception cref="FormatException">The node is not a number.</exception>
	public static double? AsDouble(this YamlNode? node, string what)
	{
		var text = node.AsString(what);
		if (text is null)
			return null;
		return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ? value : throw Wrong(node!, what, "a number");
	}

	/// <summary>The node as a boolean, or null if it is missing or null.</summary>
	/// <exception cref="FormatException">The node is not true or false.</exception>
	public static bool? AsBool(this YamlNode? node, string what)
	{
		var text = node.AsString(what);
		return text switch
		{
			null => null,
			"true" or "True" or "TRUE" => true,
			"false" or "False" or "FALSE" => false,
			_ => throw Wrong(node!, what, "true or false"),
		};
	}

	/// <summary>The node as a list of strings: a sequence of scalars, or a single scalar as a one-item list.</summary>
	/// <exception cref="FormatException">An item is not a scalar.</exception>
	public static List<string> AsStringList(this YamlNode? node, string what)
	{
		switch (node)
		{
			case null:
				return [];
			case YamlScalar { IsNull: true }:
				return [];
			case YamlScalar s:
				return [s.Value];
			case YamlSeq seq:
				var list = new List<string>();
				foreach (var item in seq.Items)
					list.Add(item.AsString(what) ?? throw Wrong(item, what, "a value"));
				return list;
			default:
				throw Wrong(node, what, "a list of values");
		}
	}

	private static FormatException Wrong(YamlNode node, string what, string expected) =>
		new(node.Line > 0 ? $"{what} (line {node.Line}) must be {expected}." : $"{what} must be {expected}.");
}
