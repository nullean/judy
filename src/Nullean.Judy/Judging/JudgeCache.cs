using Nullean.Judy.Yaml;

namespace Nullean.Judy.Judging;

/// <summary>What a person did with an LLM label.</summary>
public enum LabelStatus
{
	/// <summary>Not looked at yet.</summary>
	Pending,

	/// <summary>A person agreed; it then counts like a human rating.</summary>
	Approved,

	/// <summary>A person disagreed; it is ignored and not asked for again.</summary>
	Rejected,
}

/// <summary>One cached LLM verdict.</summary>
/// <param name="QueryId">The judged query's id.</param>
/// <param name="DocId">The document id, normalised.</param>
/// <param name="Grade">The grade the model gave.</param>
/// <param name="Model">The model that gave it.</param>
/// <param name="PromptVersion">The prompt version it was asked with.</param>
/// <param name="Key">A hash of query, document text, model and prompt version.</param>
/// <param name="Rationale">The model's reason.</param>
/// <param name="Title">The document's title, kept so review needs no search.</param>
/// <param name="Snippet">The start of the document's text, kept for the same reason.</param>
/// <param name="Status">What a person did with it.</param>
public sealed record LlmLabel(
	string QueryId,
	string DocId,
	int Grade,
	string Model,
	string PromptVersion,
	string Key,
	string? Rationale,
	string? Title,
	string? Snippet,
	LabelStatus Status = LabelStatus.Pending
);

/// <summary>The checked-in file of LLM verdicts, <c>{set}.llm.yaml</c>. Later entries for the same query and document win.</summary>
public sealed class JudgeCache
{
	private readonly List<LlmLabel> _entries;

	/// <summary>Creates a cache from entries in file order.</summary>
	public JudgeCache(IEnumerable<LlmLabel>? entries = null) => _entries = entries?.ToList() ?? [];

	/// <summary>All entries in file order.</summary>
	public IReadOnlyList<LlmLabel> Entries => _entries;

	/// <summary>The path next to a judgement set: <c>x.judgements.yaml</c> becomes <c>x.llm.yaml</c>.</summary>
	public static string PathFor(string setPath)
	{
		var dir = Path.GetDirectoryName(setPath) ?? "";
		var name = Path.GetFileName(setPath);
		var stem = name.EndsWith(".judgements.yaml", StringComparison.Ordinal) ? name[..^".judgements.yaml".Length] : Path.GetFileNameWithoutExtension(name);
		return Path.Combine(dir, stem + ".llm.yaml");
	}

	/// <summary>Reads a cache; a missing file is an empty cache.</summary>
	/// <exception cref="FormatException">The file is not a valid cache.</exception>
	public static JudgeCache Load(string path)
	{
		if (!File.Exists(path))
			return new JudgeCache();
		try
		{
			var root = YamlText.Parse(File.ReadAllText(path)).AsMap("The cache");
			var entries = new List<LlmLabel>();
			foreach (var item in root?["entries"].AsSeq("entries")?.Items ?? [])
			{
				var map = item.AsMap("An entry") ?? throw new FormatException("An entry is empty.");
				entries.Add(new LlmLabel(
					map["query"].AsString("query") ?? throw new FormatException($"An entry on line {map.Line} has no query."),
					map["doc"].AsString("doc") ?? throw new FormatException($"An entry on line {map.Line} has no doc."),
					map["grade"].AsInt("grade") ?? throw new FormatException($"An entry on line {map.Line} has no grade."),
					map["model"].AsString("model") ?? "",
					map["prompt"].AsString("prompt") ?? "",
					map["key"].AsString("key") ?? "",
					map["rationale"].AsString("rationale"),
					map["title"].AsString("title"),
					map["snippet"].AsString("snippet"),
					map["status"].AsString("status") switch
					{
						"approved" => LabelStatus.Approved,
						"rejected" => LabelStatus.Rejected,
						null or "pending" => LabelStatus.Pending,
						var other => throw new FormatException($"The status '{other}' on line {map.Line} must be pending, approved or rejected."),
					}
				));
			}

			return new JudgeCache(entries);
		}
		catch (FormatException e)
		{
			throw new FormatException($"{path}: {e.Message}", e);
		}
	}

	/// <summary>Adds an entry; it supersedes earlier ones for the same query and document.</summary>
	public void Add(LlmLabel label) => _entries.Add(label);

	/// <summary>The entry in force for a query and document: the last one in the file.</summary>
	public LlmLabel? Current(string queryId, string docId)
	{
		for (var i = _entries.Count - 1; i >= 0; i--)
		{
			if (_entries[i].QueryId == queryId && _entries[i].DocId == docId)
				return _entries[i];
		}

		return null;
	}

	/// <summary>Replaces the entry in force for a query and document with a copy carrying <paramref name="status"/>.</summary>
	public void SetStatus(string queryId, string docId, LabelStatus status)
	{
		for (var i = _entries.Count - 1; i >= 0; i--)
		{
			if (_entries[i].QueryId == queryId && _entries[i].DocId == docId)
			{
				_entries[i] = _entries[i] with { Status = status };
				return;
			}
		}
	}

	/// <summary>Writes the cache.</summary>
	public void Save(string path)
	{
		var seq = new YamlSeq();
		foreach (var e in _entries)
		{
			var map = new YamlMap()
				.Add("query", e.QueryId)
				.Add("doc", e.DocId)
				.Add("grade", e.Grade)
				.Add("model", e.Model)
				.Add("prompt", e.PromptVersion)
				.Add("key", e.Key);
			if (e.Status != LabelStatus.Pending)
				map.Add("status", e.Status == LabelStatus.Approved ? "approved" : "rejected");
			if (e.Rationale is not null)
				map.Add("rationale", e.Rationale);
			if (e.Title is not null)
				map.Add("title", e.Title);
			if (e.Snippet is not null)
				map.Add("snippet", e.Snippet);
			seq.Add(map);
		}

		var root = new YamlMap().Add("entries", seq);
		var tmp = path + ".tmp";
		File.WriteAllText(tmp, YamlText.Write(root));
		File.Move(tmp, path, overwrite: true);
	}
}
