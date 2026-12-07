using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Advising;

/// <summary>What <see cref="TriageReport"/> needs to write the commands to run next, exactly as a person would type them.</summary>
/// <param name="SetPath">The set as the person named it.</param>
/// <param name="Target">The target spec as the person named it.</param>
/// <param name="ConfigPath">The <c>--config</c> they passed, or null.</param>
/// <param name="ResultsPath">Where <c>judy run</c> keeps this set and target's results, to compare a change against.</param>
/// <param name="SetName">The set's name.</param>
public sealed record TriageContext(string SetPath, string Target, string? ConfigPath, string ResultsPath, string SetName);

/// <summary>Writes a <see cref="TriageResult"/> as text for a person or as JSON for a program, with the commands that come next.</summary>
public static class TriageReport
{
	/// <summary>Above this share of unjudged top-k documents, a miss may only mean nobody rated the page that was returned.</summary>
	public const double UnreliableShare = 0.25;

	/// <summary>Pages in one judge call, for the estimate.</summary>
	private const int PagesPerJudgeCall = 5;

	private static readonly (MissKind Kind, string Title, string Meaning)[] Buckets =
	[
		(MissKind.Stale, "stale", "every relevant page is missing from the index; no search can find it. Fix the set or the content."),
		(MissKind.Pending, "pending review", "a model grade nobody reviewed marks a relevant page above the first rated one. Reviewing decides it."),
		(MissKind.UnjudgedAbove, "unjudged above", "pages nobody rated rank above the first relevant one, so this may be a false miss. Judging decides it."),
		(MissKind.NotRetrieved, "not retrieved", "no relevant page is in the top results: a matching problem (fields, analysis, synonyms)."),
		(MissKind.RankedLow, "ranked low", "a relevant page is returned but not first: a ranking problem (weights, boosts, fusion)."),
	];

	/// <summary>The commands to run next, in order, each with why.</summary>
	public static IReadOnlyList<NextStep> Next(TriageResult result, TriageContext context, int diagnoseQueries = 3)
	{
		List<NextStep> steps = [];
		var common = Common(context);
		if (result.In(MissKind.Pending).Count > 0)
			steps.Add(
				new NextStep(
					$"judy review {ShellWords.Quote(context.SetPath)}",
					$"{result.In(MissKind.Pending).Count} model grades decide a miss; approve or reject them. It is free."
				)
			);

		var unjudged = result.In(MissKind.UnjudgedAbove);
		if (unjudged.Count > 0 || result.UnjudgedShare > UnreliableShare)
		{
			var pages = unjudged.Count > 0 ? unjudged.Sum(m => m.Unjudged) : result.UnjudgedHits;
			var calls = Math.Max(1, (pages + PagesPerJudgeCall - 1) / PagesPerJudgeCall);
			steps.Add(
				new NextStep(
					$"judy judge {ShellWords.Quote(context.SetPath)} --target {ShellWords.Quote(context.Target)}{common} --dry-run",
					$"counts the model calls first (about {calls.ToString(CultureInfo.InvariantCulture)} for the pages above these misses); then run it with --max-calls, and review"
				)
			);
		}

		var tunable = result.In(MissKind.NotRetrieved).Concat(result.In(MissKind.RankedLow)).Take(diagnoseQueries).ToList();
		if (tunable.Count > 0)
		{
			var ids = string.Join(" ", tunable.Select(m => "--query " + ShellWords.Quote(m.Id)));
			steps.Add(
				new NextStep(
					$"judy diagnose {ShellWords.Quote(context.SetPath)} --target {ShellWords.Quote(context.Target)}{common} {ids} --dry-run",
					"asks a model why these queries miss, with the request and the results in front of it; drop --dry-run to send it"
				)
			);
		}

		if (result.In(MissKind.Stale).Count > 0)
			steps.Add(
				new NextStep(
					$"judy run {ShellWords.Quote(context.SetPath)} --target {ShellWords.Quote(context.Target)}{common}",
					"the stale queries are listed in the results; remove or re-judge them in the set"
				)
			);

		if (result.Misses.Count > 0)
		{
			steps.Add(
				new NextStep(
					$"judy compare {ShellWords.Quote(context.ResultsPath)} {ShellWords.Quote(context.Target)} --set {ShellWords.Quote(context.SetPath)}{common}",
					"after a change: `judy run` keeps today's results as the baseline; compare pairs every query with itself and shows what got better and worse"
				)
			);
		}

		return steps;
	}

	/// <summary>The report for a person.</summary>
	/// <param name="result">The classified run.</param>
	/// <param name="context">The commands' arguments.</param>
	/// <param name="maxListed">How many queries to list per bucket.</param>
	public static string Text(TriageResult result, TriageContext context, int maxListed = 5)
	{
		var sb = new StringBuilder();
		var missed = result.Misses.Count;
		sb.AppendLine(
			string.Create(
				CultureInfo.InvariantCulture,
				$"triage {context.SetName} on {context.Target}: {result.Scorable} queries with something relevant known, {result.Answered} answered first, {missed} not"
			)
		);
		if (result.Errors > 0)
			Line(sb, $"{result.Errors} searches failed and are in no bucket");
		sb.AppendLine(
			string.Create(
				CultureInfo.InvariantCulture,
				$"{result.UnjudgedHits} of {result.ReturnedHits} returned top results are unjudged ({result.UnjudgedShare * 100:0}%)"
			)
		);
		if (result.UnjudgedShare > UnreliableShare)
			sb.AppendLine("  Many results are unrated, so a miss may only mean nobody rated the page that came back. Judge before you tune.");
		sb.AppendLine();

		foreach (var (kind, title, meaning) in Buckets)
		{
			var queries = result.In(kind);
			Line(sb, $"{title} ({queries.Count}): {meaning}");
			foreach (var query in queries.Take(maxListed))
				Line(sb, $"  {Describe(query)}");
			if (queries.Count > maxListed)
				Line(sb, $"  … {queries.Count - maxListed} more (--max-listed to see them)");
		}

		var next = Next(result, context);
		sb.AppendLine();
		if (next.Count == 0)
		{
			sb.AppendLine("next: nothing to fix on this set. To check a later change, run `judy run` now to keep this as the baseline.");
			return sb.ToString();
		}

		sb.AppendLine("next:");
		foreach (var step in next)
		{
			Line(sb, $"  {step.Command}");
			Line(sb, $"      {step.Why}");
		}

		return sb.ToString();
	}

	/// <summary>The report for a program: counts, every miss with its bucket, and the next commands.</summary>
	public static JsonObject Json(TriageResult result, TriageContext context)
	{
		var misses = new JsonArray();
		foreach (var miss in result.Misses)
		{
			misses.Add(
				(JsonNode)new JsonObject
				{
					["id"] = miss.Id,
					["q"] = miss.Q,
					["kind"] = Slug(miss.Kind),
					["first_trusted_rank"] = miss.FirstTrustedRank,
					["unjudged_above"] = miss.Unjudged,
					["pending_above"] = miss.Pending,
				}
			);
		}

		var counts = new JsonObject();
		foreach (var (kind, _, _) in Buckets)
			counts[Slug(kind)] = result.In(kind).Count;
		var next = new JsonArray();
		foreach (var step in Next(result, context))
			next.Add((JsonNode)new JsonObject { ["command"] = step.Command, ["why"] = step.Why });
		return new JsonObject
		{
			["set"] = context.SetName,
			["target"] = context.Target,
			["scorable"] = result.Scorable,
			["answered"] = result.Answered,
			["errors"] = result.Errors,
			["unjudged_share"] = Math.Round(result.UnjudgedShare, 4),
			["counts"] = counts,
			["misses"] = misses,
			["next"] = next,
		};
	}

	private static void Line(StringBuilder sb, FormattableString text) => sb.AppendLine(text.ToString(CultureInfo.InvariantCulture));

	private static string Describe(TriagedQuery query)
	{
		var found = query.FirstTrustedRank is { } rank ? $"first rated relevant page at rank {rank}" : "no rated relevant page returned";
		var extra = query.Kind switch
		{
			MissKind.UnjudgedAbove => $", {query.Unjudged} unjudged above it",
			MissKind.Pending => $", {query.Pending} unreviewed model grades above it",
			_ => "",
		};
		var label = query.Id == query.Q ? $"\"{query.Q}\"" : $"{query.Id}  \"{query.Q}\"";
		return $"{label}  {found}{extra}";
	}

	private static string Slug(MissKind kind) => kind switch
	{
		MissKind.Stale => "stale",
		MissKind.Pending => "pending",
		MissKind.UnjudgedAbove => "unjudged_above",
		MissKind.NotRetrieved => "not_retrieved",
		_ => "ranked_low",
	};

	private static string Common(TriageContext context) => context.ConfigPath is null ? "" : $" --config {ShellWords.Quote(context.ConfigPath)}";
}

/// <summary>One command to run next and why.</summary>
public sealed record NextStep(string Command, string Why);

/// <summary>Writes arguments the way a person would type them into a shell.</summary>
public static class ShellWords
{
	/// <summary>Quotes an argument only when a shell would split or expand it.</summary>
	public static string Quote(string value) =>
		value.Length > 0 && value.All(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.' or '/' or ':' or '=' or ',')
			? value
			: "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

	/// <summary>Splits a command line the way a shell would: spaces separate words, and single or double quotes keep one together.</summary>
	/// <exception cref="FormatException">A quote is never closed.</exception>
	public static IReadOnlyList<string> Split(string line)
	{
		List<string> words = [];
		var word = new System.Text.StringBuilder();
		var started = false;
		char? quote = null;
		for (var i = 0; i < line.Length; i++)
		{
			var c = line[i];
			if (quote is { } q)
			{
				if (c == q)
					quote = null;
				else if (c == '\\' && q == '"' && i + 1 < line.Length && line[i + 1] is '"' or '\\')
					word.Append(line[++i]);
				else
					word.Append(c);
			}
			else if (c == '\\' && i + 1 < line.Length)
			{
				word.Append(line[++i]);
				started = true;
			}
			else if (c is '\'' or '"')
			{
				quote = c;
				started = true;
			}
			else if (char.IsWhiteSpace(c))
			{
				if (started)
					words.Add(word.ToString());
				word.Clear();
				started = false;
			}
			else
			{
				word.Append(c);
				started = true;
			}
		}

		if (quote is not null)
			throw new FormatException("A quote is never closed.");
		if (started)
			words.Add(word.ToString());
		return words;
	}
}
