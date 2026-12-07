using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace Nullean.Judy.Advising;

/// <summary>What running a step costs or needs.</summary>
public enum StepCost
{
	/// <summary>Searches only.</summary>
	Free,

	/// <summary>Calls a model. The command given counts the calls first (<c>--dry-run</c>).</summary>
	Model,

	/// <summary>Needs a person to decide: approving grades, adopting a change.</summary>
	Person,
}

/// <summary>One step of the plan.</summary>
/// <param name="Command">The command to run, as typed.</param>
/// <param name="Why">Why this step comes now.</param>
/// <param name="Cost">What it costs or needs.</param>
public sealed record PlanStep(string Command, string Why, StepCost Cost);

/// <summary>Turns the state of every set and target into the order an expert would work in. It plans and runs nothing.</summary>
public static class ImprovePlan
{
	/// <summary>The most steps of one kind in the first part of the plan.</summary>
	public const int MaxSettleSteps = 3;

	private static bool IsJudge(StatusReport.Health h) => h.Command.StartsWith("judy judge", StringComparison.Ordinal);

	/// <summary>The steps, in order.</summary>
	/// <param name="cells">Every set on every target, as <c>judy status</c> runs them.</param>
	/// <param name="targetsWithKnobs">The targets that declare <c>knobs:</c>.</param>
	/// <param name="directory">The folder argument to repeat, or null.</param>
	/// <param name="configPath">The <c>--config</c> to repeat, or null.</param>
	public static IReadOnlyList<PlanStep> Build(IReadOnlyList<StatusCell> cells, IReadOnlySet<string> targetsWithKnobs, string? directory, string? configPath)
	{
		var common = (directory is null ? "" : " " + ShellWords.Quote(directory)) + (configPath is null ? "" : " --config " + ShellWords.Quote(configPath));
		var cfg = configPath is null ? "" : " --config " + ShellWords.Quote(configPath);
		List<PlanStep> steps = [];

		// 1. what is broken or untrustworthy comes before any tuning. A project can have dozens of such problems, and a plan of fifty
		// steps is not a plan: take the few that matter most and point at status for the rest.
		var health = StatusReport.HealthOf(cells, configPath);
		var unjudged = cells.Where(c => c.Triage is not null).ToDictionary(c => (c.Set, c.Target), c => c.Triage!.In(MissKind.UnjudgedAbove).Count);
		var others = health.Where(h => !IsJudge(h)).ToList();
		var judges = health.Where(IsJudge).OrderByDescending(h => unjudged.GetValueOrDefault((h.Set, h.Target))).ToList();
		foreach (var h in others.Take(MaxSettleSteps))
			steps.Add(
				new PlanStep(
					h.Command,
					$"{h.Set} on {h.Target}: {h.Problem}",
					h.Command.StartsWith("judy review", StringComparison.Ordinal) || h.Command.StartsWith("judy import", StringComparison.Ordinal)
						? StepCost.Person
						: StepCost.Free
				)
			);
		foreach (var h in judges.Take(MaxSettleSteps))
		{
			steps.Add(new PlanStep(h.Command, $"{h.Set} on {h.Target}: {h.Problem}", StepCost.Model));
			steps.Add(
				new PlanStep(
					h.Command.Replace(" --dry-run", " --max-calls N", StringComparison.Ordinal),
					"run this once the count above looks right. It sends the model calls; N is the most it may make",
					StepCost.Model
				)
			);
		}

		var left = Math.Max(others.Count - MaxSettleSteps, 0) + Math.Max(judges.Count - MaxSettleSteps, 0);
		if (left > 0)
			steps.Add(
				new PlanStep(
					$"judy status{common}",
					string.Create(
						CultureInfo.InvariantCulture,
						$"{left} more problems of this kind, in the order they matter least. Run improve again after these"
					),
					StepCost.Free
				)
			);

		var withIssues = cells.Where(c => c.Triage is not null).SelectMany(c => c.Triage!.Misses.Select(m => new Miss(c.Set, c.SetPath, c.Target, m))).ToList();
		var issues = IssuesReport.Group(withIssues);
		if (issues.Count == 0)
		{
			// a status step is already there when more problems were left over: the same command twice is noise
			if (steps.Count > 0 && steps[^1].Command == $"judy status{common}")
				return steps;
			steps.Add(
				new PlanStep(
					$"judy status{common}",
					"no real misses are left. Run status again after the steps above, and add queries if the sets are small",
					StepCost.Free
				)
			);
			return steps;
		}

		// 2. the biggest real problem
		var top = issues[0];
		steps.Add(
			new PlanStep(
				$"judy issues{common}",
				string.Create(
					CultureInfo.InvariantCulture,
					$"{issues.Count} groups of real misses. The first ({top.Misses.Count} queries, impact {top.Impact}) is the one to work on"
				),
				StepCost.Free
			)
		);
		var (cellSet, cellSetPath, cellTarget) = top.Misses.GroupBy(m => (m.Set, m.SetPath, m.Target)).OrderByDescending(g => g.Count()).First().Key;
		var ids = string.Join(
			" ",
			top.Misses.Where(m => m.Set == cellSet && m.Target == cellTarget).Take(5).Select(m => "--query " + ShellWords.Quote(m.Query.Id))
		);
		var target = ShellWords.Quote(cellTarget);
		steps.Add(
			new PlanStep(
				$"judy diagnose {ShellWords.Quote(cellSetPath)} --target {target}{cfg} {ids} --dry-run",
				"a model reads the group's queries together with the request and says what decides the order. Drop --dry-run to send it. Read the answer as a lead",
				StepCost.Model
			)
		);

		// 3. a number, or a change
		var knobTarget = withIssues.Select(m => m.Target.Split(':')[0]).FirstOrDefault(targetsWithKnobs.Contains);
		if (knobTarget is not null)
			steps.Add(
				new PlanStep(
					$"judy tune {ShellWords.Quote(cellSetPath)} --target {ShellWords.Quote(knobTarget)}{cfg}",
					"the target declares knobs: this tries their values and keeps one only if it holds on queries it did not use. No model call",
					StepCost.Free
				)
			);
		steps.Add(new PlanStep($"judy experiment start \"what you change\"{common}", "records every set and target before the change", StepCost.Free));
		steps.Add(new PlanStep("(make the change in the search code or the target's params)", "one change at a time", StepCost.Person));
		steps.Add(new PlanStep($"judy experiment check{common}", "runs everything again; blocks on a significant drop or a broken gate", StepCost.Free));
		steps.Add(
			new PlanStep(
				"judy experiment adopt --note \"why\"  (or reject --note \"why it failed\")",
				"a person decides, and the journal keeps why",
				StepCost.Person
			)
		);
		return steps;
	}

	/// <summary>
	/// The steps <c>improve --run</c> may run: the free ones from the start of the plan, up to the first step that spends money, needs a
	/// person, or holds a placeholder to fill in. Nothing after that step runs, because what follows depends on its outcome.
	/// </summary>
	public static IReadOnlyList<PlanStep> Runnable(IReadOnlyList<PlanStep> steps) =>
		[
			.. steps.TakeWhile(
				s => s.Cost == StepCost.Free && s.Command.StartsWith("judy ", StringComparison.Ordinal) &&
					!s.Command.Contains("what you change", StringComparison.Ordinal)
			),
		];

	/// <summary>The plan as text.</summary>
	public static string Text(IReadOnlyList<PlanStep> steps)
	{
		var sb = new StringBuilder();
		sb.AppendLine("plan: nothing below has run. Steps marked [model] spend money, so each starts with a count; [person] needs a decision.");
		var n = 0;
		foreach (var step in steps)
		{
			n++;
			var mark = step.Cost switch
			{
				StepCost.Model => " [model]",
				StepCost.Person => " [person]",
				_ => "",
			};
			sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{n}.{mark} {step.Command}"));
			sb.Append("     ").AppendLine(step.Why);
		}

		sb.AppendLine();
		sb.AppendLine("next: run step 1, then judy improve again. The plan changes as the sets get trustworthy.");
		return sb.ToString();
	}

	/// <summary>The plan as data.</summary>
	public static JsonObject Json(IReadOnlyList<PlanStep> steps)
	{
		var list = new JsonArray();
		foreach (var step in steps)
			list.Add((JsonNode)new JsonObject { ["command"] = step.Command, ["why"] = step.Why, ["cost"] = step.Cost.ToString().ToLowerInvariant() });
		return new JsonObject { ["steps"] = list };
	}
}
