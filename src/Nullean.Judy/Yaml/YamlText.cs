using System.Text;
using System.Text.RegularExpressions;
using SharpYaml;
using SharpYaml.Events;

namespace Nullean.Judy.Yaml;

/// <summary>Reads and writes the YAML subset judy uses: mappings, sequences and scalars, with anchors and aliases resolved.</summary>
public static partial class YamlText
{
	/// <summary>Parses the first document of <paramref name="yaml"/>. An empty text is a null scalar.</summary>
	/// <exception cref="FormatException">The text is not valid YAML, or repeats a key in one mapping.</exception>
	public static YamlNode Parse(string yaml)
	{
		ArgumentNullException.ThrowIfNull(yaml);
		try
		{
			var parser = Parser.CreateParser(new StringReader(yaml), 256);
			Dictionary<string, YamlNode> anchors = [with(StringComparer.Ordinal)];
			while (parser.MoveNext())
			{
				if (parser.Current is not DocumentStart)
					continue;
				if (!parser.MoveNext())
					break;
				return parser.Current is DocumentEnd ? YamlScalar.Parsed("", false, 0) : Read(parser, anchors);
			}

			return YamlScalar.Parsed("", false, 0);
		}
		catch (YamlException e)
		{
			throw new FormatException(e.Message, e);
		}
	}

	private static YamlNode Read(IParser parser, Dictionary<string, YamlNode> anchors)
	{
		var current = parser.Current ?? throw new FormatException("The YAML ended unexpectedly.");
		var line = current.Start.Line + 1;
		switch (current)
		{
			case AnchorAlias alias:
				return anchors.TryGetValue(alias.Value, out var target)
					? target
					: throw new FormatException($"The alias *{alias.Value} on line {line} has no anchor.");
			case Scalar scalar:
				var quoted = !(scalar.Style is ScalarStyle.Plain or ScalarStyle.Any) || !scalar.IsPlainImplicit;
				var node = YamlScalar.Parsed(scalar.Value, quoted, line);
				Remember(anchors, scalar.Anchor, node);
				return node;
			case SequenceStart sequence:
				var seq = new YamlSeq { Line = line };
				while (parser.MoveNext() && parser.Current is not SequenceEnd)
					seq.Items.Add(Read(parser, anchors));
				Remember(anchors, sequence.Anchor, seq);
				return seq;
			case MappingStart mapping:
				var map = new YamlMap { Line = line };
				HashSet<string> keys = [with(StringComparer.Ordinal)];
				while (parser.MoveNext() && parser.Current is not MappingEnd)
				{
					var keyLine = parser.Current.Start.Line + 1;
					if (Read(parser, anchors) is not YamlScalar key)
						throw new FormatException($"Only scalar keys are supported; the key on line {keyLine} is not one.");
					if (!keys.Add(key.Value))
						throw new FormatException($"The key '{key.Value}' appears twice in one mapping, on line {keyLine}.");
					parser.MoveNext();
					map.Entries.Add(new(key.Value, Read(parser, anchors)));
				}

				Remember(anchors, mapping.Anchor, map);
				return map;
			default:
				throw new FormatException($"Unexpected {current.GetType().Name} on line {line}.");
		}
	}

	private static void Remember(Dictionary<string, YamlNode> anchors, string? anchor, YamlNode node)
	{
		if (!string.IsNullOrEmpty(anchor))
			anchors[anchor] = node;
	}

	/// <summary>Writes a node as block-style YAML with two-space indentation and a trailing newline.</summary>
	public static string Write(YamlNode node)
	{
		var sb = new StringBuilder();
		switch (node)
		{
			case YamlMap { Entries.Count: > 0 } map:
				WriteMap(sb, map, 0);
				break;
			case YamlSeq { Items.Count: > 0 } seq:
				WriteSeq(sb, seq, 0);
				break;
			default:
				sb.Append(Inline(node)).Append('\n');
				break;
		}

		return sb.ToString();
	}

	private static void WriteMap(StringBuilder sb, YamlMap map, int indent)
	{
		foreach (var (key, value) in map.Entries)
		{
			sb.Append(' ', indent).Append(Key(key)).Append(':');
			WriteValue(sb, value, indent);
		}
	}

	private static void WriteSeq(StringBuilder sb, YamlSeq seq, int indent)
	{
		foreach (var item in seq.Items)
		{
			sb.Append(' ', indent).Append('-');
			switch (item)
			{
				case YamlMap { Entries.Count: > 0 } map:
					// first entry shares the dash's line; the rest align under it
					var inner = new StringBuilder();
					WriteMap(inner, map, indent + 2);
					sb.Append(' ').Append(inner.ToString().AsSpan(indent + 2));
					break;
				case YamlSeq { Items.Count: > 0 } nested:
					sb.Append('\n');
					WriteSeq(sb, nested, indent + 2);
					break;
				default:
					sb.Append(' ').Append(Inline(item)).Append('\n');
					break;
			}
		}
	}

	private static void WriteValue(StringBuilder sb, YamlNode value, int indent)
	{
		switch (value)
		{
			case YamlMap { Entries.Count: > 0 } map:
				sb.Append('\n');
				WriteMap(sb, map, indent + 2);
				break;
			case YamlSeq { Items.Count: > 0 } seq:
				sb.Append('\n');
				WriteSeq(sb, seq, indent + 2);
				break;
			default:
				sb.Append(' ').Append(Inline(value)).Append('\n');
				break;
		}
	}

	private static string Inline(YamlNode node) => node switch
	{
		YamlMap => "{}",
		YamlSeq => "[]",
		YamlScalar { IsNull: true } => "null",
		YamlScalar { IsString: false } number => number.Value,
		YamlScalar text => Quote(text.Value),
		_ => "null",
	};

	private static string Key(string key) => Quote(key);

	/// <summary>The text as a plain scalar when that reads back as the same string, else double-quoted.</summary>
	private static string Quote(string value)
	{
		if (value.Length > 0 && PlainSafe().IsMatch(value) && !Reserved(value))
			return value;
		var sb = new StringBuilder("\"");
		foreach (var c in value)
		{
			switch (c)
			{
				case '\\':
					sb.Append("\\\\");
					break;
				case '"':
					sb.Append("\\\"");
					break;
				case '\n':
					sb.Append("\\n");
					break;
				case '\r':
					sb.Append("\\r");
					break;
				case '\t':
					sb.Append("\\t");
					break;
				case < ' ':
					sb.Append("\\u").Append(((int)c).ToString("x4", System.Globalization.CultureInfo.InvariantCulture));
					break;
				default:
					sb.Append(c);
					break;
			}
		}

		return sb.Append('"').ToString();
	}

	private static bool Reserved(string value) =>
		value.ToLowerInvariant() is "true" or "false" or "null" or "yes" or "no" or "on" or "off" or "y" or "n" or "~";

	// Starts with a letter, '/' or '_', so it is never a number, and holds no ': ', ' #', quotes or flow characters.
	[GeneratedRegex(@"^[A-Za-z_/][A-Za-z0-9_./@%+=-]*( [A-Za-z0-9_./@%+=-]+)*$")]
	private static partial Regex PlainSafe();
}
