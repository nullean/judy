using AwesomeAssertions;
using Nullean.Judy.Cli;

namespace Nullean.Judy.Tests;

public class ScaffoldTests
{
	[Test]
	public void The_command_is_called_judy() => JudyInfo.CommandName.Should().Be("judy");

	[Test]
	public void Version_prints_the_command_name_and_exits_zero()
	{
		var writer = new StringWriter();

		JudyCommands.Version(writer).Should().Be(0);

		writer.ToString().Should().StartWith("judy ");
	}
}
