using AwesomeAssertions;
using Nullean.Judy.Cli;
using Nullean.Judy.Judging;
using Nullean.Judy.Running;
using Nullean.Judy.Synthesis;

namespace Nullean.Judy.Tests;

public class SynthesisTests
{
	private static readonly Hit Doc = new("/d1", "Configure text analysis", "How to configure a custom analyzer.", null);

	[Test]
	public void Parse_keeps_queries_with_their_style_and_drops_the_title_empties_and_repeats()
	{
		var answer =
			"""
			```json
			[{"q":"custom analyzer","style":"keyword"},
			 {"q":"How do I set up my own analyzer?","style":"Question"},
			 {"q":"Configure text analysis","style":"keyword"},
			 {"q":"  ","style":"keyword"},
			 {"q":"CUSTOM ANALYZER","style":"keyword"},
			 {"q":"odd style","style":"weird"}]
			```
			""";

		var queries = Synthesizer.Parse(answer, Doc);

		queries
			.Select(q => (q.Text, q.Style))
			.Should()
			.Equal(("custom analyzer", "keyword"), ("How do I set up my own analyzer?", "question"), ("odd style", "keyword"));
	}

	[Test]
	public void Parse_rejects_an_answer_without_a_json_array()
	{
		var act = () => Synthesizer.Parse("sorry", Doc);
		act.Should().Throw<SynthesisFormatException>();
	}

	[Test]
	public void Sample_is_deterministic_and_independent_of_input_order()
	{
		var docs = Enumerable.Range(1, 30).Select(i => new Hit($"/d{i}", null, null, null)).ToList();

		var a = Synthesizer.Sample(docs, 10);
		var b = Synthesizer.Sample(docs.AsEnumerable().Reverse(), 10);

		a.Should().HaveCount(10);
		a.Select(h => h.Id).Should().Equal(b.Select(h => h.Id));
	}

	[Test]
	public void The_prompt_carries_the_document_and_cuts_long_text()
	{
		var prompt = Synthesizer.BuildPrompt(new Hit("/x", "T", new string('a', 5000), null), 3);

		prompt.Should().Contain("Write 3 queries").And.Contain("Title: T");
		prompt.Length.Should().BeLessThan(3200);
		prompt.Should().NotContain("/x");
	}

	private sealed class Chat(Func<string, string> answer) : IChatClient
	{
		public List<string> Prompts { get; } = [];

		public string Model => "scripted";

		public Task<string> CompleteAsync(string system, string user, CancellationToken cancellationToken)
		{
			lock (Prompts)
				Prompts.Add(user);
			return Task.FromResult(answer(user));
		}
	}

	[Test]
	public async Task The_command_builds_a_set_merging_a_query_asked_for_two_documents_and_reports_failures()
	{
		var dir = Directory.CreateTempSubdirectory("judy-syn-").FullName;
		try
		{
			File.WriteAllText(
				Path.Combine(dir, "corpus.ndjson"),
				"""
				{"index":{"_id":"a"}}
				{"url":"/a","title":"Alpha","body":"about alpha"}
				{"index":{"_id":"b"}}
				{"url":"/b","title":"Beta","body":"about beta"}
				{"url":"/c","title":"Gamma","body":"about gamma"}
				"""
			);
			var chat = new Chat(
				prompt => prompt.Contains("Title: Alpha")
					? """[{"q":"shared topic","style":"keyword"},{"q":"what is alpha about","style":"question"}]"""
					: prompt.Contains("Title: Beta") ? """[{"q":"Shared Topic","style":"keyword"}]""" : "no json here"
			);
			var output = new StringWriter();
			var error = new StringWriter();
			var cli = new JudyCli(output, error, dir, _ => null, null, null, (_, _, _, _) => chat);

			var code = await cli.SynthesizeAsync(
				"corpus.ndjson",
				"url",
				"title",
				["body"],
				2,
				10,
				"syn",
				null,
				null,
				null,
				null,
				10,
				false,
				2,
				CancellationToken.None
			);

			// /c fails (no json), so the exit says something went wrong while the rest is still written
			code.Should().Be(ExitCode.Io);
			error.ToString().Should().Contain("failed: /c");
			var yaml = File.ReadAllText(Path.Combine(dir, "syn.judgements.yaml"));
			var set = Nullean.Judy.Model.JudgementSet.Parse(yaml);
			set.Queries.Should().HaveCount(2);
			var shared = set.Queries.Single(q => q.Q.Equals("shared topic", StringComparison.OrdinalIgnoreCase));
			shared.Ratings.Select(r => (r.Key, r.Value)).Should().BeEquivalentTo([("/a", 3), ("/b", 3)]);
			shared.Tags.Should().Equal("style:keyword");
			set.Queries.Single(q => q.Q.Contains("alpha")).Tags.Should().Equal("style:question");
			chat.Prompts.Should().HaveCount(3);

			output.GetStringBuilder().Clear();
			var dry = await new JudyCli(output, error, dir, _ => null, null, null, (_, _, _, _) => chat).SynthesizeAsync(
				"corpus.ndjson",
				"url",
				"title",
				["body"],
				2,
				2,
				null,
				null,
				null,
				null,
				null,
				10,
				true,
				1,
				CancellationToken.None
			);
			dry.Should().Be(ExitCode.Ok);
			output.ToString().Should().Contain("Nothing was sent").And.Contain("2 of 3 documents");
			chat.Prompts.Should().HaveCount(3);
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}

	[Test]
	public async Task A_corpus_without_the_id_field_is_a_usage_error()
	{
		var dir = Directory.CreateTempSubdirectory("judy-syn-").FullName;
		try
		{
			File.WriteAllText(Path.Combine(dir, "c.ndjson"), """{"x":1}""");
			var error = new StringWriter();

			var code = await new JudyCli(new StringWriter(), error, dir, _ => null).SynthesizeAsync(
				"c.ndjson",
				"url",
				null,
				null,
				2,
				5,
				null,
				null,
				null,
				null,
				null,
				10,
				false,
				1,
				CancellationToken.None
			);

			code.Should().Be(ExitCode.Usage);
			error.ToString().Should().Contain("--id");
		}
		finally
		{
			Directory.Delete(dir, true);
		}
	}
}
