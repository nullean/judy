using Nullean.Judy.Yaml;

namespace Nullean.Judy.Grading;

/// <summary>A passage the system sent to the model, in the order it sent it.</summary>
/// <param name="Id">The document id, as the judgements write ids.</param>
/// <param name="Text">The passage text, when the system recorded it.</param>
public sealed record ContextPassage(string Id, string? Text = null);

/// <summary>What a system answered for one query of a judgement set.</summary>
public sealed class AnswerEntry
{
	/// <summary>The id of the query in the judgement set.</summary>
	public required string Query { get; init; }

	/// <summary>The answer text. Null only when <see cref="Error"/> says why generation failed.</summary>
	public string? Answer { get; init; }

	/// <summary>The ids of the documents the answer cites, as the judgements write ids.</summary>
	public IReadOnlyList<string> Citations { get; init; } = [];

	/// <summary>The passages sent to the model, in the order sent.</summary>
	public IReadOnlyList<ContextPassage> Context { get; init; } = [];

	/// <summary>Free numbers the system recorded, such as <c>latency_ms</c>, <c>input_tokens</c>, <c>output_tokens</c> and <c>cost</c>.</summary>
	public IReadOnlyList<KeyValuePair<string, double>> Meta { get; init; } = [];

	/// <summary>Why generation failed, or null when it did not.</summary>
	public string? Error { get; init; }
}

/// <summary>Answers a system recorded for a judgement set: <c>{set}.{target}.answers.yaml</c>. Judy reads the file and never calls the system.</summary>
public sealed class AnswerSet
{
	private static readonly string[] RootKeys = ["set", "target", "model", "answers"];
	private static readonly string[] EntryKeys = ["query", "answer", "citations", "context", "meta", "error"];
	private static readonly string[] PassageKeys = ["id", "text"];

	/// <summary>The name of the judgement set the answers are for, when the file says.</summary>
	public string? Set { get; init; }

	/// <summary>The system that wrote the answers. A gate names it.</summary>
	public required string Target { get; init; }

	/// <summary>The model that generated the answers, when the file says.</summary>
	public string? Model { get; init; }

	/// <summary>One entry per answered query.</summary>
	public required IReadOnlyList<AnswerEntry> Answers { get; init; }

	/// <summary>The file the answers were read from, if any.</summary>
	public string? SourcePath { get; init; }

	/// <summary>The path next to a judgement set: <c>x.judgements.yaml</c> and a target <c>candidate</c> give <c>x.candidate.answers.yaml</c>.</summary>
	public static string PathFor(string setPath, string target)
	{
		var dir = Path.GetDirectoryName(setPath) ?? "";
		return Path.Combine(dir, StemOf(setPath) + "." + target + ".answers.yaml");
	}

	/// <summary>The answers files beside a set, <c>x.*.answers.yaml</c>, in name order.</summary>
	public static IReadOnlyList<string> Candidates(string setPath)
	{
		var dir = Path.GetDirectoryName(Path.GetFullPath(setPath)) ?? ".";
		var prefix = StemOf(setPath) + ".";
		if (!Directory.Exists(dir))
			return [];
		return [
			.. Directory
				.EnumerateFiles(dir, "*.answers.yaml")
				.Where(f => Path.GetFileName(f).StartsWith(prefix, StringComparison.Ordinal))
				.Order(StringComparer.Ordinal),
		];
	}

	private static string StemOf(string setPath)
	{
		var name = Path.GetFileName(setPath);
		return name.EndsWith(".judgements.yaml", StringComparison.Ordinal) ? name[..^".judgements.yaml".Length] : Path.GetFileNameWithoutExtension(name);
	}

	/// <summary>Reads answers from a file.</summary>
	/// <exception cref="FormatException">The file is not a valid answers file; the message names the file and line.</exception>
	public static AnswerSet Load(string path)
	{
		try
		{
			return Parse(File.ReadAllText(path), path);
		}
		catch (FormatException e)
		{
			throw new FormatException($"{path}: {e.Message}", e);
		}
	}

	/// <summary>Reads answers from YAML text.</summary>
	/// <exception cref="FormatException">The text is not a valid answers file.</exception>
	public static AnswerSet Parse(string yaml, string? sourcePath = null)
	{
		var root = YamlText.Parse(yaml).AsMap("The answers file") ?? throw new FormatException("The answers file is empty.");
		RejectUnknown(root, RootKeys, "the answers file");
		var target = root["target"].AsString("target");
		if (string.IsNullOrWhiteSpace(target))
			throw new FormatException("The answers file has no target: name the system that wrote the answers, for example target: candidate.");

		var list = root["answers"].AsSeq("answers") ?? throw new FormatException("The answers file has no answers.");
		List<AnswerEntry> entries = [];
		HashSet<string> seen = [with(StringComparer.Ordinal)];
		foreach (var item in list.Items)
		{
			var map = item.AsMap("An answer") ?? throw new FormatException($"An answer (line {item.Line}) is empty.");
			RejectUnknown(map, EntryKeys, $"the answer on line {map.Line}");
			var query = map["query"].AsString("query");
			if (string.IsNullOrWhiteSpace(query))
				throw new FormatException($"The answer on line {map.Line} has no query: give the id of a query in the judgement set.");
			if (!seen.Add(query))
				throw new FormatException($"The query '{query}' (line {map.Line}) has two answers; keep one.");

			var error = map["error"].AsString("error");
			if (error is not null && string.IsNullOrWhiteSpace(error))
				throw new FormatException($"The error of query '{query}' (line {map["error"]!.Line}) is empty; say why generation failed.");
			var answer = map["answer"].AsString("answer");
			if (error is null && string.IsNullOrWhiteSpace(answer))
				throw new FormatException($"The answer of query '{query}' (line {map.Line}) has no text. Write answer, or error to say why generation failed.");

			var context = ReadContext(map["context"], query, map.Line, error is not null);
			entries.Add(new AnswerEntry
			{
				Query = query,
				Answer = answer,
				Citations = ReadIds(map["citations"], "citations", query),
				Context = context,
				Meta = ReadMeta(map["meta"], query),
				Error = error,
			});
		}

		return new AnswerSet
		{
			Set = root["set"].AsString("set"),
			Target = target,
			Model = root["model"].AsString("model"),
			Answers = entries,
			SourcePath = sourcePath,
		};
	}

	private static void RejectUnknown(YamlMap map, string[] known, string where)
	{
		foreach (var (key, value) in map.Entries)
		{
			if (!known.Contains(key, StringComparer.Ordinal))
				throw new FormatException($"Unknown key '{key}' in {where} (line {value.Line}). The keys are {string.Join(", ", known)}.");
		}
	}

	private static List<string> ReadIds(YamlNode? node, string key, string query)
	{
		List<string> ids = [];
		if (node is null or YamlScalar { IsNull: true })
			return ids;
		var seq = node.AsSeq($"{key} of query '{query}'")!;
		foreach (var item in seq.Items)
		{
			var id = item.AsString($"{key} of query '{query}'");
			if (string.IsNullOrWhiteSpace(id))
				throw new FormatException($"{key} of query '{query}' (line {item.Line}) has an empty id.");
			ids.Add(id);
		}

		return ids;
	}

	private static List<ContextPassage> ReadContext(YamlNode? node, string query, int line, bool failed)
	{
		List<ContextPassage> passages = [];
		var seq = node.AsSeq($"context of query '{query}'");
		if (seq is null)
		{
			if (node is null && !failed)
				throw new FormatException(
					$"The answer of query '{query}' (line {line}) has no context. List the passages sent to the model, or write context: [] when none were sent."
				);
			return passages;
		}

		foreach (var item in seq.Items)
		{
			var map = item.AsMap($"A context passage of query '{query}'") ??
				throw new FormatException($"A context passage of query '{query}' (line {item.Line}) is empty.");
			RejectUnknown(map, PassageKeys, $"a context passage of query '{query}' (line {map.Line})");
			var id = map["id"].AsString("id");
			if (string.IsNullOrWhiteSpace(id))
				throw new FormatException($"A context passage of query '{query}' (line {map.Line}) has no id.");
			passages.Add(new ContextPassage(id, map["text"].AsString("text")));
		}

		return passages;
	}

	private static List<KeyValuePair<string, double>> ReadMeta(YamlNode? node, string query)
	{
		List<KeyValuePair<string, double>> meta = [];
		foreach (var (key, value) in node.AsMap($"meta of query '{query}'")?.Entries ?? [])
		{
			if (value.AsDouble($"meta.{key} of query '{query}'") is not { } number)
				throw new FormatException($"meta.{key} of query '{query}' (line {value.Line}) needs a number.");
			if (!double.IsFinite(number))
				throw new FormatException($"meta.{key} of query '{query}' (line {value.Line}) must be a finite number.");
			meta.Add(new(key, number));
		}

		return meta;
	}

	/// <summary>Writes the answers as YAML, in the shape <see cref="Parse"/> reads.</summary>
	public string ToYaml()
	{
		var root = new YamlMap();
		if (Set is not null)
			root.Add("set", Set);
		root.Add("target", Target);
		if (Model is not null)
			root.Add("model", Model);
		var answers = new YamlSeq();
		foreach (var entry in Answers)
		{
			var map = new YamlMap().Add("query", entry.Query);
			if (entry.Answer is not null)
				map.Add("answer", entry.Answer);
			if (entry.Citations.Count > 0)
			{
				var citations = new YamlSeq();
				foreach (var id in entry.Citations)
					citations.Add(id);
				map.Add("citations", citations);
			}

			if (entry.Context.Count > 0 || entry.Error is null)
			{
				var context = new YamlSeq();
				foreach (var passage in entry.Context)
				{
					var p = new YamlMap().Add("id", passage.Id);
					if (passage.Text is not null)
						p.Add("text", passage.Text);
					context.Add(p);
				}

				map.Add("context", context);
			}

			if (entry.Meta.Count > 0)
			{
				var meta = new YamlMap();
				foreach (var (key, value) in entry.Meta)
					meta.Add(key, value);
				map.Add("meta", meta);
			}

			if (entry.Error is not null)
				map.Add("error", entry.Error);
			answers.Add(map);
		}

		root.Add("answers", answers);
		return YamlText.Write(root);
	}
}
