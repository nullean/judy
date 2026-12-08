using System.Globalization;
using Nullean.Judy.Advising;

namespace Nullean.Judy.Cli;

/// <summary>What the person should do next, in the guide's improve step.</summary>
internal enum GuideAction
{
	/// <summary>Too many returned pages have no grade for the score to mean much: have the judge model rate them.</summary>
	Judge,

	/// <summary>Grades wait for the person's approval.</summary>
	Review,

	/// <summary>The score can be trusted: look for what to improve.</summary>
	Improve,
}

/// <summary>
/// Reads the cells of a run as a person would: is the score good, can it be trusted, what next. It holds no text of commands; the guide runs
/// the steps itself.
/// </summary>
/// <param name="Headline">The score in words.</param>
/// <param name="Scale">What the bands of the score mean.</param>
/// <param name="Trust">Why the score can or cannot be trusted yet, in one sentence.</param>
/// <param name="Action">The one thing to do next.</param>
/// <param name="UnratedPages">How many returned top results have no grade, summed over the cells.</param>
/// <param name="PendingGrades">How many model grades wait for approval.</param>
internal sealed record GuideVerdict(string Headline, string Scale, string Trust, GuideAction Action, int UnratedPages, int PendingGrades)
{
	/// <summary>The score bands for success@1, which is the share of queries whose first result is a right answer.</summary>
	public const string BandsText = "below 0.25 is poor, 0.25 to 0.5 fair, 0.5 to 0.75 good, above 0.75 strong";

	/// <summary>The band a success@1 value falls in.</summary>
	public static string Band(double value) => value switch
	{
		< 0.25 => "poor",
		< 0.5 => "fair",
		< 0.75 => "good",
		_ => "strong",
	};

	/// <summary>A bar of <paramref name="width"/> cells, filled in proportion to <paramref name="value"/> (0 to 1).</summary>
	public static string Bar(double value, int width = 20)
	{
		var filled = (int)Math.Round(Math.Clamp(value, 0, 1) * width);
		return new string('█', filled) + new string('░', width - filled);
	}

	/// <summary>Reads the cells. Cells that failed to run are ignored: the guide reports those on its own.</summary>
	public static GuideVerdict Of(IReadOnlyList<StatusCell> cells)
	{
		var ok = cells.Where(c => c.Error is null && c.Metrics.ContainsKey("success@1")).ToList();
		if (ok.Count == 0)
			return new GuideVerdict("I could not score your search yet.", BandsText, "No query ran to the end.", GuideAction.Improve, 0, 0);
		var queries = Math.Max(ok.Sum(c => c.Queries), 1);
		var first = ok.Sum(c => c.Metrics["success@1"] * c.Queries) / queries;
		var pages = ok.Where(c => c.Triage is not null).Sum(c => c.Triage!.ReturnedHits);
		var unrated = ok.Where(c => c.Triage is not null).Sum(c => c.Triage!.UnjudgedHits);
		var share = pages == 0 ? 0 : (double)unrated / pages;
		var pending = ok.Sum(c => c.PendingGrades);
		var percent = (first * 100).ToString("0", CultureInfo.InvariantCulture);
		var headline =
			$"For {percent}% of your {queries} queries the first result is a right answer ({Band(first)}). success@1 is {first.ToString("0.000", CultureInfo.InvariantCulture)}.";

		if (share > TriageReport.UnreliableShare)
		{
			var shareText = (share * 100).ToString("0", CultureInfo.InvariantCulture);
			return new GuideVerdict(
				headline,
				BandsText,
				$"But {shareText}% of the pages your search returns have never been rated, so some of the misses may be wrong. Rate them first.",
				GuideAction.Judge,
				unrated,
				pending
			);
		}

		if (pending > 0)
			return new GuideVerdict(
				headline,
				BandsText,
				$"{pending} grades from the model wait for you to approve them. Until you do, they do not count.",
				GuideAction.Review,
				unrated,
				pending
			);
		return new GuideVerdict(
			headline,
			BandsText,
			"Nearly every page your search returns has a grade, so this score is one you can trust.",
			GuideAction.Improve,
			unrated,
			pending
		);
	}
}
