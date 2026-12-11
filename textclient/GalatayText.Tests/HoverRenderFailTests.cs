using Xunit;
using GalatayText;

namespace GalatayText.Tests;

/// <summary>2026-12-11 (task 4): a crashed hovercheck renderer (exit != 0, traceback on stderr) used to surface only as
/// "not settled: 0 of 3 readings" and was retried identically on all 6 tries. The failure reason now names the exit code
/// and the traceback's last stderr line, and the checks stop on it.</summary>
public class HoverRenderFailTests
{
    [Fact]
    public void Reason_names_the_exit_code_and_the_last_stderr_line()
    {
        var tb = "Traceback (most recent call last):\n  File \"look_scope.py\", line 162, in _floor_under\nTypeError: unsupported operand type(s) for -: 'NoneType' and 'float'\n";
        Assert.Equal("render failed (exit 1): TypeError: unsupported operand type(s) for -: 'NoneType' and 'float'", Hover.HoverRenderFailReason(1, tb));
    }

    [Fact]
    public void Reason_skips_blank_trailing_lines()
    {
        Assert.Equal("render failed (exit 3): ValueError: boom", Hover.HoverRenderFailReason(3, "ValueError: boom\n\n  \n"));
    }

    [Fact]
    public void Reason_without_stderr_is_the_exit_code_alone()
    {
        Assert.Equal("render failed (exit 2)", Hover.HoverRenderFailReason(2, ""));
        Assert.Equal("render failed (exit 2)", Hover.HoverRenderFailReason(2, null));
        Assert.Equal("render failed (exit 2)", Hover.HoverRenderFailReason(2, "  \n\n"));
    }
}
