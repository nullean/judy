using System.Globalization;
using System.Text;
using Nullean.Judy.Advising;

namespace Nullean.Judy.Judging;

/// <summary>How often a person agreed with the model's labels of one grade.</summary>
/// <param name="Grade">The grade the model gave.</param>
/// <param name="Approved">Labels of this grade a person approved.</param>
/// <param name="Rejected">Labels of this grade a person rejected.</param>
/// <param name="Pending">Labels of this grade nobody has looked at.</param>
public sealed record GradeAgreement(int Grade, int Approved, int Rejected, int Pending)
{
	/// <summary>How many a person has looked at.</summary>
	public int Reviewed => Approved + Rejected;

	/// <summary>The share of reviewed labels a person agreed with, or null when none was reviewed.</summary>
	public double? Rate => Reviewed == 0 ? null : (double)Approved / Reviewed;

	/// <summary>Whether the labels still waiting can be approved without looking at each one.</summary>
	public bool Trusted => Reviewed >= Calibration.MinReviewed && Rate >= Calibration.TrustedRate;
}

/// <summary>Measures where the model's labels can be trusted, from the ones a person has reviewed.</summary>
public static class Calibration
{
	/// <summary>The fewest reviewed labels of a grade before agreement says anything.</summary>
	public const int MinReviewed = 10;

	/// <summary>The share a person must agree with before the rest of the grade is approved in bulk.</summary>
	public const double TrustedRate = 0.95;

	/// <summary>
	/// Picks up to <paramref name="size"/> pending labels, taking turns between grades so a rare grade is not drowned by a common one.
	/// Within a grade the order follows the label's key, a hash, so the pick does not favour early queries and repeats exactly.
	/// </summary>
	public static IReadOnlyList<LlmLabel> Sample(IEnumerable<LlmLabel> pending, int size)
	{
		var groups = pending.GroupBy(l => l.Grade).OrderBy(g => g.Key).Select(g => new Queue<LlmLabel>(g.OrderBy(l => l.Key, StringComparer.Ordinal))).ToList();
		List<LlmLabel> picked = [];
		while (picked.Count < size && groups.Any(g => g.Count > 0))
			foreach (var g in groups)
				if (picked.Count < size && g.Count > 0)
					picked.Add(g.Dequeue());
		return picked;
	}

	/// <summary>The agreement per grade over the current labels, lowest grade first.</summary>
	public static IReadOnlyList<GradeAgreement> Agreement(IEnumerable<LlmLabel> current) =>
		[
			.. current
				.GroupBy(l => l.Grade)
				.OrderBy(g => g.Key)
				.Select(
					g => new GradeAgreement(
						g.Key,
						g.Count(l => l.Status == LabelStatus.Approved),
						g.Count(l => l.Status == LabelStatus.Rejected),
						g.Count(l => l.Status == LabelStatus.Pending)
					)
				),
		];

	/// <summary>The report: one line per grade, and what to do about it.</summary>
	/// <param name="agreement">The agreement per grade.</param>
	/// <param name="setPath">The set as the person named it, for the commands.</param>
	public static string Text(IReadOnlyList<GradeAgreement> agreement, string setPath)
	{
		var sb = new StringBuilder();
		var set = ShellWords.Quote(setPath);
		sb.AppendLine("agreement between the model and you, by the grade the model gave:");
		foreach (var a in agreement)
		{
			var rate = a.Rate is { } r ? (r * 100).ToString("0", CultureInfo.InvariantCulture) + "%" : "-";
			sb.AppendLine(
				string.Create(
					CultureInfo.InvariantCulture,
					$"  grade {a.Grade}: you agreed with {a.Approved} of {a.Reviewed} reviewed ({rate}), {a.Pending} waiting"
				)
			);
			if (a.Pending == 0)
				continue;
			if (a.Trusted)
				sb
					.Append("      safe to approve in bulk: judy review ")
					.Append(set)
					.Append(" --approve-grade ")
					.AppendLine(a.Grade.ToString(CultureInfo.InvariantCulture));
			else if (a.Reviewed < MinReviewed)
				sb.AppendLine(
					string.Create(
						CultureInfo.InvariantCulture,
						$"      too few reviewed to say: review {MinReviewed - a.Reviewed} more with judy review {set} --calibrate"
					)
				);
			else
				sb.Append("      the model is wrong too often here: review these one by one with judy review ").AppendLine(set);
		}

		return sb.ToString();
	}
}
