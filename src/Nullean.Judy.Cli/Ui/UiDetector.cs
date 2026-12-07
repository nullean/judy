namespace Nullean.Judy.Cli.Ui;

/// <summary>Decides between the rich and the plain form of <see cref="IUi"/>.</summary>
internal static class UiDetector
{
	/// <summary>
	/// True when the rich form should run: a person is at a terminal, and nothing asked for plain text. It is false when output or input is
	/// redirected, when <c>--plain</c> is given, when <c>NO_COLOR</c> or <c>CI</c> is set, and when <c>TERM</c> is <c>dumb</c>.
	/// </summary>
	/// <param name="outputRedirected">Standard output goes to a pipe or a file.</param>
	/// <param name="inputRedirected">Standard input comes from a pipe or a file.</param>
	/// <param name="plain">The person passed <c>--plain</c>.</param>
	/// <param name="environment">Reads an environment variable.</param>
	public static bool UseRich(bool outputRedirected, bool inputRedirected, bool plain, Func<string, string?> environment) =>
		!plain && !outputRedirected && !inputRedirected && string.IsNullOrEmpty(environment("NO_COLOR")) && string.IsNullOrEmpty(environment("CI")) &&
			!string.Equals(environment("TERM"), "dumb", StringComparison.OrdinalIgnoreCase);

	/// <summary>The form for this process.</summary>
	public static IUi Create(bool plain, Func<string, string?> environment) =>
		UseRich(Console.IsOutputRedirected, Console.IsInputRedirected, plain, environment)
			? new RichUi(Spectre.Console.AnsiConsole.Console)
			: new PlainUi(Console.Out, Console.In, interactive: !Console.IsInputRedirected && !Console.IsOutputRedirected);
}
