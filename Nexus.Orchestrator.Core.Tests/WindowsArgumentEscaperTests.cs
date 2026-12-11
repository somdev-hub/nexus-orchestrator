using Nexus.Orchestrator.Core.Processes;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class WindowsArgumentEscaperTests
{
    [Theory]
    [InlineData("simple", "simple")]
    [InlineData("", "\"\"")]
    [InlineData("hello world", "\"hello world\"")]
    [InlineData("a\"b", "\"a\\\"b\"")]
    [InlineData("a b\\", "\"a b\\\\\"")]
    [InlineData("a\\\\\"b", "\"a\\\\\\\\\\\"b\"")]
    public void Escapes_like_create_process(string input, string expected)
    {
        Assert.Equal(expected, WindowsArgumentEscaper.Escape(input));
    }

    [Fact]
    public void Joins_arguments_with_spaces()
    {
        var result = WindowsArgumentEscaper.Join(new[] { "run", "hello world", "" });

        Assert.Equal("run \"hello world\" \"\"", result);
    }

    [Theory]
    [InlineData("run dev", new[] { "run", "dev" })]
    [InlineData("  run   dev  ", new[] { "run", "dev" })]
    [InlineData("\"hello world\" x", new[] { "hello world", "x" })]
    [InlineData("", new string[0])]
    public void Splits_a_command_line(string input, string[] expected)
    {
        Assert.Equal(expected, WindowsArgumentEscaper.Split(input));
    }

    [Fact]
    public void Split_round_trips_escaped_arguments()
    {
        var arguments = new[] { "run", "hello world", "", "a\"b", "a b\\", "a\\\\\"b" };

        Assert.Equal(arguments, WindowsArgumentEscaper.Split(WindowsArgumentEscaper.Join(arguments)));
    }
}
