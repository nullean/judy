using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Judging;

namespace Nullean.Judy.Tests;

public class CalibrationTests
{
	private const string Set = "name: fruit\nk: 5\nqueries:\n  - q: yellow fruit\n    id: q1\n    ratings: {/banana: 3}\n";

	private static LlmLabel Label(int n, int grade, LabelStatus status = LabelStatus.Pending) =>
		new("q1", $"/d{n}", grade, "m", "v1", $"k{n:000}", "because", "t", "s", status);

	[Test]
	public void Sample_takes_turns_between_grades_and_repeats_exactly()
	{
		var pending = Enumerable.Range(0, 40).Select(n => Label(n, 0)).Concat(Enumerable.Range(40, 3).Select(n => Label(n, 3))).ToList();

		var sample = Calibration.Sample(pending, 6);

		sample.Count(l => l.Grade == 3).Should().Be(3);
		sample.Count(l => l.Grade == 0).Should().Be(3);
		Calibration.Sample(pending, 6).Select(l => l.Key).Should().Equal(sample.Select(l => l.Key));
		Calibration.Sample(pending, 100).Should().HaveCount(43);
	}

	[Test]
	public void A_grade_is_trusted_only_with_enough_reviewed_and_enough_agreement()
	{
		new GradeAgreement(0, 10, 0, 5).Trusted.Should().BeTrue();
		new GradeAgreement(0, 9, 0, 5).Trusted.Should().BeFalse("nine reviewed is too few");
		new GradeAgreement(0, 18, 1, 5).Trusted.Should().BeFalse("95% is the floor and 18 of 19 is 94.7%");
		new GradeAgreement(0, 19, 1, 5).Trusted.Should().BeTrue();
		new GradeAgreement(0, 0, 0, 5).Rate.Should().BeNull();
	}

	[Test]
	public void Agreement_counts_per_grade_and_the_text_says_what_to_run()
	{
		List<LlmLabel> labels =
		[
			.. Enumerable.Range(0, 10).Select(n => Label(n, 0, LabelStatus.Approved)),
			Label(20, 0),
			.. Enumerable.Range(30, 4).Select(n => Label(n, 2, n < 32 ? LabelStatus.Approved : LabelStatus.Rejected)),
			Label(40, 2)
		];

		var agreement = Calibration.Agreement(labels);
		var text = Calibration.Text(agreement, "fruit.judgements.yaml");

		agreement.Select(a => (a.Grade, a.Approved, a.Rejected, a.Pending)).Should().Equal((0, 10, 0, 1), (2, 2, 2, 1));
		text.Should().Contain("judy review fruit.judgements.yaml --approve-grade 0");
		text.Should().Contain("too few reviewed to say").And.NotContain("--approve-grade 2");
	}

	[Test]
	public void Review_calibrate_asks_about_a_sample_and_bulk_approval_needs_the_agreement()
	{
		using var dir = new Dir();
		new JudgeCache(Enumerable.Range(0, 12).Select(n => Label(n, 0)).Concat(Enumerable.Range(20, 12).Select(n => Label(n, 2)))).Save(
			Path.Combine(dir.Path, "fruit.llm.yaml")
		);
		var cli = dir.Cli();

		var refused = cli.ApproveGrade("fruit.judgements.yaml", 0, false);
		refused.Should().NotBe(ExitCode.Ok);

		cli.Calibrate("fruit.judgements.yaml", 20, new StringReader(string.Join("\n", Enumerable.Repeat("a", 20)))).Should().Be(ExitCode.Ok);
		var after = JudgeCache.Load(Path.Combine(dir.Path, "fruit.llm.yaml"));
		after.Entries.Count(e => e.Status == LabelStatus.Approved).Should().Be(20);
		after.Entries.Count(e => e.Grade == 0 && e.Status == LabelStatus.Approved).Should().Be(10);

		dir.Cli().ApproveGrade("fruit.judgements.yaml", 0, false).Should().Be(ExitCode.Ok);
		var done = JudgeCache.Load(Path.Combine(dir.Path, "fruit.llm.yaml"));
		done.Entries.Where(e => e.Grade == 0).Should().OnlyContain(e => e.Status == LabelStatus.Approved);
		done.Entries.Count(e => e.Grade == 2 && e.Status == LabelStatus.Pending).Should().Be(2);
	}

	[Test]
	public void Review_calibrate_with_a_rejection_stays_below_trust()
	{
		using var dir = new Dir();
		new JudgeCache(Enumerable.Range(0, 14).Select(n => Label(n, 3))).Save(Path.Combine(dir.Path, "fruit.llm.yaml"));

		dir.Cli().Calibrate("fruit.judgements.yaml", 12, new StringReader("a\na\na\na\na\na\na\na\na\na\nr\nr\n")).Should().Be(ExitCode.Ok);

		dir.Cli().ApproveGrade("fruit.judgements.yaml", 3, false).Should().NotBe(ExitCode.Ok);
		dir.Cli().ApproveGrade("fruit.judgements.yaml", 3, true).Should().Be(ExitCode.Ok);
	}

	private sealed class Dir : IDisposable
	{
		public string Path { get; } = Directory.CreateTempSubdirectory("judy-").FullName;

		public Dir() => File.WriteAllText(System.IO.Path.Combine(Path, "fruit.judgements.yaml"), Set);

		public JudyCli Cli() => new(new StringWriter(), new StringWriter(), Path, _ => null);

		public void Dispose() => Directory.Delete(Path, true);
	}
}
