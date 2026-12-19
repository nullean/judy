using Nullean.Judy.Model;

namespace Nullean.Judy.Import;

/// <summary>Adds one query to a judgement set file as text, so the comments and the layout of the rest of the file stay as they are.</summary>
public static class SetAppender
{
	/// <summary>
	/// Returns the file's text with <paramref name="query"/> added at the end of its <c>queries:</c> list. The result is parsed again, so a
	/// file this cannot extend (the list is not last, or the layout differs) is refused and nothing is written.
	/// </summary>
	/// <exception cref="FormatException">The query is already in the set, the file cannot be extended, or the result does not parse.</exception>
	public static string Append(string fileText, JudgedQuery query)
	{
		var before = JudgementSet.Parse(fileText);
		if (before.Queries.Any(q => string.Equals(q.Id, query.Id, StringComparison.Ordinal) || string.Equals(q.Q, query.Q, StringComparison.OrdinalIgnoreCase)))
			throw new FormatException($"The set already has the query \"{query.Q}\" (id {query.Id}).");

		var block = BlockOf(query);

		var text = fileText.Replace("\r\n", "\n", StringComparison.Ordinal);
		string result;
		var empty = text.Split('\n').Select((l, i) => (l, i)).FirstOrDefault(x => x.l.TrimEnd() == "queries: []");
		if (empty.l is not null)
		{
			var all = text.Split('\n');
			all[empty.i] = "queries:\n" + block;
			result = string.Join('\n', all);
		}
		else
			result = text.TrimEnd('\n') + "\n" + block + "\n";

		JudgementSet after;
		try
		{
			after = JudgementSet.Parse(result);
		}
		catch (FormatException e)
		{
			throw new FormatException($"The file's layout cannot be extended as text ({e.Message}). Add the query by hand.");
		}

		if (after.Queries.Count != before.Queries.Count + 1 || after.Queries[^1].Id != query.Id)
			throw new FormatException("The query would not end up last in the file's queries: list, so it was not added. Add it by hand.");
		return result;
	}

	/// <summary>The lines the writer that makes every set gives one query.</summary>
	private static string BlockOf(JudgedQuery query)
	{
		var lines = new JudgementSet { Name = "x", K = 1, Queries = [query] }.ToYaml().Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
		var start = Array.FindIndex(lines, l => l == "queries:");
		return string.Join('\n', lines.Skip(start + 1)).TrimEnd('\n');
	}

	/// <summary>
	/// Returns the file's text with <paramref name="pages"/> rated 3 on the query that has <paramref name="id"/>. It replaces that query's
	/// lines only when they read exactly as judy writes them, so a hand-formatted query is refused, not rewritten.
	/// </summary>
	/// <param name="fileText">The file's text.</param>
	/// <param name="id">The id of the query to rate.</param>
	/// <param name="pages">The ids to rate 3.</param>
	/// <param name="intent">Why those pages are right, added to the query's <c>intent</c> as a new sentence when it has one. Null leaves it.</param>
	/// <param name="requiredRank">The rank the first relevant page must reach. Null leaves the query's own.</param>
	/// <param name="tags">Tags to add to the query.</param>
	/// <exception cref="FormatException">No such query, or its lines are not the ones judy writes.</exception>
	public static string Rate(
		string fileText,
		string id,
		IReadOnlyList<string> pages,
		string? intent = null,
		int? requiredRank = null,
		IReadOnlyList<string>? tags = null
	)
	{
		var set = JudgementSet.Parse(fileText);
		var query = set.Queries.FirstOrDefault(q => string.Equals(q.Id, id, StringComparison.Ordinal)) ??
			throw new FormatException($"The set has no query with the id {id}.");
		var rated = new JudgedQuery
		{
			Id = query.Id,
			Q = query.Q,
			Intent = AddSentence(query.Intent, intent),
			Tags = [.. query.Tags, .. (tags ?? []).Where(t => !query.Tags.Contains(t))],
			RequiredRank = requiredRank ?? query.RequiredRank,
			Answerable = query.Answerable,
			MustInclude = query.MustInclude,
			MustNot = query.MustNot,
			Ratings = [.. query.Ratings.Where(r => !pages.Contains(r.Key)), .. pages.Select(p => new KeyValuePair<string, int>(p, 3))],
		};
		var text = fileText.Replace("\r\n", "\n", StringComparison.Ordinal);
		var old = BlockOf(query);
		var at = text.IndexOf(old, StringComparison.Ordinal);
		if (at < 0 || text.IndexOf(old, at + 1, StringComparison.Ordinal) >= 0)
			throw new FormatException($"The lines of \"{query.Q}\" are not laid out as judy writes them, so they were not changed. Add the ratings by hand.");
		var result = text[..at] + BlockOf(rated) + text[(at + old.Length)..];
		var after = JudgementSet.Parse(result);
		if (after.Queries.Count != set.Queries.Count || after.Queries.First(q => q.Id == id).Ratings.Count != rated.Ratings.Count)
			throw new FormatException("The ratings would not land on the query, so nothing was changed. Add them by hand.");
		return result;
	}

	/// <summary>The existing text with <paramref name="added"/> after it as a new sentence, or whichever is not blank.</summary>
	public static string? AddSentence(string? existing, string? added)
	{
		if (string.IsNullOrWhiteSpace(added))
			return existing;
		if (string.IsNullOrWhiteSpace(existing))
			return added.Trim();
		var first = existing.TrimEnd();
		return (first.EndsWith('.') ? first : first + ".") + " " + added.Trim();
	}
}
