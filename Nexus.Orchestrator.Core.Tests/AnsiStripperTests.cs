using Nexus.Orchestrator.Core.Logs;

namespace Nexus.Orchestrator.Core.Tests;

public sealed class AnsiStripperTests
{
    [Fact]
    public void Removes_sgr_color_sequences()
    {
        Assert.Equal("ERROR boom", AnsiStripper.Strip("\u001b[31mERROR\u001b[0m boom"));
    }

    [Fact]
    public void Removes_osc_title_sequences()
    {
        Assert.Equal("hello", AnsiStripper.Strip("\u001b]0;title\u0007hello"));
    }

    [Fact]
    public void Leaves_plain_text_untouched()
    {
        const string text = "no escapes here";
        Assert.Same(text, AnsiStripper.Strip(text));
    }

    [Fact]
    public void Handles_empty_input()
    {
        Assert.Equal(string.Empty, AnsiStripper.Strip(string.Empty));
    }
}
