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
}
