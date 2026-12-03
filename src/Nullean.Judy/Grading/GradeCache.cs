using Nullean.Judy.Yaml;

namespace Nullean.Judy.Grading;

/// <summary>What a person did with a model's grade.</summary>
public enum GradeStatus
{
	/// <summary>Not looked at yet.</summary>
	Pending,

	/// <summary>A person agreed. The grade counts as human and is never graded again.</summary>
	Approved,

	/// <summary>A person set the other verdict. The grade counts as human and is never graded again.</summary>
	Overridden,
}

/// <summary>One cached verdict on one fact, claim or question of one answer.</summary>
/// <param name="QueryId">The query's id.</param>
/// <param name="Check">The check: <c>facts</c>, <c>clean</c> or <c>abstain</c>.</param>
/// <param name="Item">The fact or claim, or an empty text for <c>abstain</c>.</param>
/// <param name="Pass">True when the answer passes the check.</param>
/// <param name="Model">The grader model.</param>
/// <param name="PromptVersion">The prompt version.</param>
/// <param name="Key">A hash of what the check saw, the model and the prompt version. A model grade is reused when it matches.</param>
/// <param name="InputKey">A hash of what the check saw. A human grade is reused when it matches, whatever the model or prompt.</param>
/// <param name="Reason">The model's reason.</param>
/// <param name="Answer">The start of the answer, kept so review needs no answers file.</param>
/// <param name="Status">What a person did with it.</param>
public sealed record GradeEntry(
	string QueryId,
	string Check,
	string Item,
	bool Pass,
	string Model,
	string PromptVersion,
	string Key,
	string InputKey,
	string? Reason,
	string? Answer,
	GradeStatus Status = GradeStatus.Pending
)
{
	/// <summary>True when a person approved or overrode the grade.</summary>
	public bool IsHuman => Status != GradeStatus.Pending;
}

/// <summary>The checked-in file of grades, <c>{set}.grades.yaml</c>. The last entry for a query, check and item that fits the inputs wins.</summary>
public sealed class GradeCache
{
	private readonly List<GradeEntry> _entries;

	/// <summary>Creates a cache from entries in file order.</summary>
	public GradeCache(IEnumerable<GradeEntry>? entries = null) => _entries = entries?.ToList() ?? [];

	/// <summary>All entries in file order.</summary>
	public IReadOnlyList<GradeEntry> Entries => _entries;

	/// <summary>The path next to a judgement set: <c>x.judgements.yaml</c> becomes <c>x.grades.yaml</c>.</summary>
	public static string PathFor(string setPath)
	{
		var dir = Path.GetDirectoryName(setPath) ?? "";
		var name = Path.GetFileName(setPath);
		var stem = name.EndsWith(".judgements.yaml", StringComparison.Ordinal) ? name[..^".judgements.yaml".Length] : Path.GetFileNameWithoutExtension(name);
		return Path.Combine(dir, stem + ".grades.yaml");
	}

	/// <summary>Reads a cache. A missing file is an empty cache.</summary>
	/// <exception cref="FormatException">The file is not a valid cache.</exception>
	public static GradeCache Load(string path)
	{
		if (!File.Exists(path))
			return new GradeCache();
		try
		{
			var root = YamlText.Parse(File.ReadAllText(path)).AsMap("The grades file");
			var entries = new List<GradeEntry>();
			foreach (var item in root?["entries"].AsSeq("entries")?.Items ?? [])
			{
				var map = item.AsMap("An entry") ?? throw new FormatException("An entry is empty.");
				var check = map["check"].AsString("check") ?? throw new FormatException($"An entry on line {map.Line} has no check.");
				if (!GradeChecks.All.Contains(check, StringComparer.Ordinal))
					throw new FormatException($"The check '{check}' on line {map.Line} must be {string.Join(", ", GradeChecks.All)}.");
				entries.Add(new GradeEntry(
					map["query"].AsString("query") ?? throw new FormatException($"An entry on line {map.Line} has no query."),
					check,
					map["item"].AsString("item") ?? "",
					map["pass"].AsBool("pass") ?? throw new FormatException($"An entry on line {map.Line} has no pass."),
					map["model"].AsString("model") ?? "",
					map["prompt"].AsString("prompt") ?? "",
					map["key"].AsString("key") ?? "",
					map["input"].AsString("input") ?? "",
					map["reason"].AsString("reason"),
					map["answer"].AsString("answer"),
					map["status"].AsString("status") switch
					{
						"approved" => GradeStatus.Approved,
						"overridden" => GradeStatus.Overridden,
						null or "pending" => GradeStatus.Pending,
						var other => throw new FormatException($"The status '{other}' on line {map.Line} must be pending, approved or overridden."),
					}
				));
			}

			return new GradeCache(entries);
		}
		catch (FormatException e)
		{
			throw new FormatException($"{path}: {e.Message}", e);
		}
	}

	/// <summary>Adds an entry. It supersedes earlier ones for the same query, check and item.</summary>
	public void Add(GradeEntry entry) => _entries.Add(entry);

	/// <summary>
	/// The grade to use for a query, check and item, or null when it needs grading. A human grade whose inputs match wins, whatever the
	/// model and prompt. Otherwise a model grade whose key matches counts. Later entries win over earlier ones.
	/// </summary>
	public GradeEntry? Find(string queryId, string check, string item, string key, string inputKey)
	{
		GradeEntry? model = null;
		for (var i = _entries.Count - 1; i >= 0; i--)
		{
			var e = _entries[i];
			if (e.QueryId != queryId || e.Check != check || e.Item != item)
				continue;
			if (e.IsHuman && e.InputKey == inputKey)
				return e;
			if (model is null && !e.IsHuman && e.Key == key)
				model = e;
		}

		return model;
	}

	/// <summary>The indexes of the entries that are the last for their query, check and item, in file order.</summary>
	public IReadOnlyList<int> CurrentIndexes()
	{
		HashSet<(string, string, string)> seen = [];
		List<int> current = [];
		for (var i = _entries.Count - 1; i >= 0; i--)
		{
			var e = _entries[i];
			if (seen.Add((e.QueryId, e.Check, e.Item)))
				current.Add(i);
		}

		current.Reverse();
		return current;
	}

	/// <summary>Replaces the entry at <paramref name="index"/>.</summary>
	public void Replace(int index, GradeEntry entry) => _entries[index] = entry;

	/// <summary>Writes the cache.</summary>
	public void Save(string path)
	{
		var seq = new YamlSeq();
		foreach (var e in _entries)
		{
			var map = new YamlMap().Add("query", e.QueryId).Add("check", e.Check);
			if (e.Item.Length > 0)
				map.Add("item", e.Item);
			map.Add("pass", e.Pass).Add("model", e.Model).Add("prompt", e.PromptVersion).Add("key", e.Key).Add("input", e.InputKey);
			if (e.Status != GradeStatus.Pending)
				map.Add("status", e.Status == GradeStatus.Approved ? "approved" : "overridden");
			if (e.Reason is not null)
				map.Add("reason", e.Reason);
			if (e.Answer is not null)
				map.Add("answer", e.Answer);
			seq.Add(map);
		}

		var root = new YamlMap().Add("entries", seq);
		var tmp = path + ".tmp";
		File.WriteAllText(tmp, YamlText.Write(root));
		File.Move(tmp, path, overwrite: true);
	}
}
