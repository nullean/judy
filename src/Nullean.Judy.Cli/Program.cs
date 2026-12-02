using Nullean.Argh;
using Nullean.Judy.Cli;

var app = new ArghApp();
app.Map<JudyCommands>();

return await app.RunAsync(args);

namespace Nullean.Judy.Cli
{
	/// <summary>
	/// judy: search relevance judgements, metrics and LLM judging. Exit codes: 0 ok, 1 a gate was breached, 2 usage,
	/// 3 IO error.
	/// </summary>
	internal sealed class JudyCommands
	{
		/// <summary>Print the version of judy.</summary>
		public static int Version() => Version(Console.Out);

		internal static int Version(TextWriter output)
		{
			var version = typeof(JudyCommands)
				.Assembly
				.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
				.OfType<System.Reflection.AssemblyInformationalVersionAttribute>()
				.FirstOrDefault()?.InformationalVersion ?? "unknown";
			output.WriteLine($"{JudyInfo.CommandName} {version}");
			return 0;
		}
	}
}
