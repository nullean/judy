using AwesomeAssertions;
using Nullean.Judy.Cli.Ui;

namespace Nullean.Judy.Tests;

/// <summary>The rules of the review form, with no terminal: moving between rows, choosing a verdict, ticking reasons, typing words, submitting.</summary>
public class ReviewModelTests
{
	private static ConsoleKeyInfo K(ConsoleKey key, char c = '\0', bool shift = false) => new(c, key, shift, false, false);

	private static ReviewModel Model(out ReviewState state)
	{
		state = new ReviewState();
		return new ReviewModel(new ReviewRequest(
			"b",
			state,
			[new("g0", "x"), new("g1", "x"), new("else", "x")],
			[new("b0", "x"), new("b1", "x"), new("else", "x")]
		));
	}

	[Test]
	public void Choosing_a_verdict_with_Enter_selects_it_and_moves_to_the_first_reason()
	{
		var model = Model(out var state);
		model.OnKey(K(ConsoleKey.DownArrow));

		model.OnKey(K(ConsoleKey.Enter, '\r'));

		state.Verdict.Should().Be(1);
		model.Current.Should().Be(new ReviewRow(ReviewRowKind.Reason, 0));
		model.Menu[0].Label.Should().Be("b0", "the menu follows the verdict");
	}

	[Test]
	public void Reasons_toggle_with_Space_and_Enter_and_changing_the_verdict_clears_them_and_the_best_result()
	{
		var model = Model(out var state);
		model.OnKey(K(ConsoleKey.Enter, '\r'));
		model.OnKey(K(ConsoleKey.Spacebar, ' '));
		model.OnKey(K(ConsoleKey.DownArrow));
		model.OnKey(K(ConsoleKey.Enter, '\r'));
		model.OnKey(K(ConsoleKey.Enter, '\r'));
		state.Ticked.Should().Equal(0);
		state.BestId = "d1";

		for (var i = 0; i < 4; i++)
			model.OnKey(K(ConsoleKey.UpArrow));
		model.Current.Should().Be(new ReviewRow(ReviewRowKind.Verdict, 0));
		model.OnKey(K(ConsoleKey.DownArrow));
		model.OnKey(K(ConsoleKey.Spacebar, ' '));

		state.Verdict.Should().Be(1);
		state.Ticked.Should().BeEmpty();
		state.BestId.Should().BeNull("only a good page has a best result");
	}

	[Test]
	public void The_person_can_go_back_to_an_earlier_question_with_Up_or_Shift_Tab()
	{
		var model = Model(out _);
		model.OnKey(K(ConsoleKey.Enter, '\r'));
		model.OnKey(K(ConsoleKey.Tab, '\t'));
		model.Current.Should().Be(new ReviewRow(ReviewRowKind.Reason, 1));

		model.OnKey(K(ConsoleKey.Tab, '\t', shift: true));
		model.OnKey(K(ConsoleKey.UpArrow));

		model.Current.Should().Be(new ReviewRow(ReviewRowKind.Verdict, 2), "one row up from the first reason is the last verdict");
	}

	[Test]
	public void Typing_goes_into_the_words_box_only_when_it_has_the_cursor_and_Space_is_a_letter_there()
	{
		var model = Model(out var state);
		model.OnKey(K(ConsoleKey.DownArrow));
		model.OnKey(K(ConsoleKey.Enter, '\r'));
		model.OnKey(K(ConsoleKey.A, 'z'));
		state.Words.Should().BeEmpty("the cursor is on a reason");
		for (var i = 0; i < 3; i++)
			model.OnKey(K(ConsoleKey.DownArrow));
		model.Current.Kind.Should().Be(ReviewRowKind.Words);

		foreach (var c in "a b")
			model.OnKey(c == ' ' ? K(ConsoleKey.Spacebar, ' ') : K(ConsoleKey.A, c));
		model.OnKey(K(ConsoleKey.Backspace, '\b'));

		state.Words.Should().Be("a ");
		model.OnKey(K(ConsoleKey.Enter, '\r'));
		model.Current.Kind.Should().Be(ReviewRowKind.Submit, "a bad page has no best-result row");
	}

	[Test]
	public void A_good_page_has_a_best_result_row_that_asks_for_the_pick_and_Backspace_clears_it()
	{
		var model = Model(out var state);
		model.OnKey(K(ConsoleKey.Spacebar, ' '));
		model.Rows().Select(r => r.Kind).Should().Contain(ReviewRowKind.Best);
		while (model.Current.Kind != ReviewRowKind.Best)
			model.OnKey(K(ConsoleKey.DownArrow));

		model.OnKey(K(ConsoleKey.Enter, '\r')).Should().Be(ReviewAction.Pick);
		state.BestId = "d1";
		model.OnKey(K(ConsoleKey.Backspace, '\b'));
		state.BestId.Should().BeNull();
	}

	[Test]
	public void Submit_needs_a_verdict_and_Esc_skips()
	{
		var model = Model(out var state);
		while (model.Current.Kind != ReviewRowKind.Submit)
			model.OnKey(K(ConsoleKey.DownArrow));

		model.OnKey(K(ConsoleKey.Enter, '\r')).Should().BeNull();
		model.Message.Should().Contain("good or bad");
		model.Current.Should().Be(new ReviewRow(ReviewRowKind.Verdict, 0), "the cursor goes back to the question that is missing");

		model.OnKey(K(ConsoleKey.Spacebar, ' '));
		while (model.Current.Kind != ReviewRowKind.Submit)
			model.OnKey(K(ConsoleKey.DownArrow));
		model.OnKey(K(ConsoleKey.Enter, '\r')).Should().Be(ReviewAction.Submit);

		model.OnKey(K(ConsoleKey.Escape)).Should().Be(ReviewAction.Skip);
		state.Skipped.Should().BeTrue();
	}
}
