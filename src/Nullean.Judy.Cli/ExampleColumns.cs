using System.Globalization;
using Nullean.Judy.Running;

namespace Nullean.Judy.Cli;

/// <summary>
/// Chooses the columns of the table of search hits the guide shows, from the hits themselves and the width of the terminal. The mapping
/// in <c>docs:</c> decides what a hit holds; this decides which of it helps a person tell the documents apart. It is decided once for all
/// the hits, so the columns do not change from page to page.
/// </summary>
internal static class ExampleColumns
{
	/// <summary>What the main column of the table shows.</summary>
	internal enum Main
	{
		/// <summary>Nothing: the hits have no title and no text.</summary>
		None,
		/// <summary>The title.</summary>
		Title,
		/// <summary>The text, because there is no useful title.</summary>
		Text,
	}

	private const int MaxIdWidth = 24;
	private const int MinTextWidth = 14;

	/// <summary>The headers and the rows of <paramref name="take"/> hits from <paramref name="from"/>, laid out for <paramref name="width"/> characters.</summary>
	public static (IReadOnlyList<string> Headers, IReadOnlyList<IReadOnlyList<string>> Rows) Build(IReadOnlyList<Hit> all, int from, int take, int width)
	{
		var (hasScore, main, extraText) = Plan(all);
		List<string> headers = ["#", "id"];
		if (hasScore)
			headers.Add("score");
		if (main != Main.None)
			headers.Add(main == Main.Text ? "text" : "title");
		if (extraText)
			headers.Add("text");

		var numberWidth = all.Count.ToString(CultureInfo.InvariantCulture).Length;
		var idWidth = Math.Min(MaxIdWidth, Math.Max(2, all.Max(h => h.Id.Length)));
		var scoreWidth = hasScore ? 8 : 0;
		var separators = (headers.Count - 1) * 2;
		var room = Math.Max(MinTextWidth, width - numberWidth - idWidth - scoreWidth - separators);
		var textWidth = extraText ? Math.Max(MinTextWidth, room * 2 / 5) : 0;
		var titleWidth = Math.Max(MinTextWidth, room - textWidth);

		List<IReadOnlyList<string>> rows = [];
		for (var i = from; i < Math.Min(all.Count, from + take); i++)
		{
			var hit = all[i];
			List<string> row = [(i + 1).ToString(CultureInfo.InvariantCulture), Shorten(hit.Id, idWidth, middle: true)];
			if (hasScore)
				row.Add(hit.Score is { } s ? s.ToString("0.###", CultureInfo.InvariantCulture) : "");
			if (main != Main.None)
				row.Add(Shorten(main == Main.Text ? hit.Text : hit.Title, titleWidth));
			if (extraText)
				row.Add(Shorten(hit.Text, textWidth));
			rows.Add(row);
		}

		return (headers, rows);
	}

	/// <summary>Which columns help, from all the hits: a score that varies, a title that is more than the id, a text that tells apart what a short or repeated title does not.</summary>
	internal static (bool Score, Main Main, bool ExtraText) Plan(IReadOnlyList<Hit> all)
	{
		// a score that is the same for every hit, or missing, tells a person nothing
		var score = all.Select(h => h.Score).Where(s => s is not null).Distinct().Count() > 1;
		// a title that only repeats the id (a mapping that names the id field as title) is no title
		var titles = all.Select(h => Collapse(h.Title)).ToList();
		var hasTitle = titles.Any(t => t.Length > 0 && !all.Select(h => h.Id).Contains(t)) && titles.Count(t => t.Length > 0) >= (all.Count + 1) / 2;
		var hasText = all.Any(h => Collapse(h.Text).Length > 0);
		if (!hasTitle)
			return (score, hasText ? Main.Text : Main.None, false);

		var nonEmpty = titles.Where(t => t.Length > 0).ToList();
		var repeated = nonEmpty.Distinct(StringComparer.OrdinalIgnoreCase).Count() < nonEmpty.Count;
		var short_ = nonEmpty.Average(t => t.Length) < 25;
		return (score, Main.Title, hasText && (repeated || short_));
	}

	private static string Collapse(string? text) =>
		string.IsNullOrWhiteSpace(text) ? "" : string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

	private static string Shorten(string? text, int width, bool middle = false)
	{
		var value = Collapse(text);
		if (value.Length <= width)
			return value;
		if (middle)
		{
			var head = width / 2;
			return value[..head] + "…" + value[^(width - 1 - head)..];
		}

		return value[..(width - 3)] + "...";
	}
}
