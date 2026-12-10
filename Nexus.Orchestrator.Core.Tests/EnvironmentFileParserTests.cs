using Nexus.Orchestrator.Core.Configuration;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class EnvironmentFileParserTests
{
    [Fact]
    public void Parses_comments_export_quotes_and_escapes()
    {
        var issues = new List<ValidationIssue>();

        var values = EnvironmentFileParser.Parse(new[]
        {
            "# comment",
            "",
            "SIMPLE=value",
            "export EXPORTED=yes",
            "SPACED =   hello world   ",
            "SINGLE='literal $value'",
            "DOUBLE=\"line1\\nline2\"",
            "ESC=\"a \\\"quote\\\" and \\\\ slash\"",
            "EQUALS=a=b=c",
            "INVALID LINE"
        }, issues);

        Assert.Equal("value", values["SIMPLE"]);
        Assert.Equal("yes", values["EXPORTED"]);
        Assert.Equal("hello world", values["SPACED"]);
        Assert.Equal("literal $value", values["SINGLE"]);
        Assert.Equal("line1\nline2", values["DOUBLE"]);
        Assert.Equal("a \"quote\" and \\ slash", values["ESC"]);
        Assert.Equal("a=b=c", values["EQUALS"]);
        Assert.Single(issues);
        Assert.Contains("invalid .env line", issues[0].Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Keys_are_case_insensitive()
    {
        var values = EnvironmentFileParser.Parse(new[] { "Path=one", "PATH=two" });

        Assert.Equal("two", values["path"]);
    }
}
