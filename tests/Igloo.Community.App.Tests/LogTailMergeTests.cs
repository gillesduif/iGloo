using FluentAssertions;
using Igloo.Community.App.ViewModels;
using Xunit;

namespace Igloo.Community.App.Tests;

public sealed class LogTailMergeTests
{
    private static readonly string[] Wizard =
    [
        "2026-11-24 10:00:00.100 +01:00 [INF] Wizard: step entered\r",
        "2026-11-24 10:00:03.000 +01:00 [ERR] Wizard: preparation failed\r",
        "System.InvalidOperationException: stopped\r",
        "   at Backend.Prepare()\r",
        "",
    ];

    private static readonly string[] Backend =
    [
        "2026-11-24 10:00:01.000 +01:00 [INF] Backend: Windows gives up 0 MiB\r",
        "2026-11-24 10:00:02.000 +01:00 [INF] Backend: Reusing existing OEMDRV partition\r",
        "",
    ];

    [Fact]
    public void The_two_logs_are_shown_in_the_order_their_lines_were_written()
    {
        LogTailMerge.Merge(Wizard, Backend, 200).Should().Be(string.Join("\n",
            Wizard[0], Backend[0], Backend[1], Wizard[1], Wizard[2], Wizard[3]));
    }

    [Fact]
    public void A_stack_trace_stays_with_its_line_and_the_newest_lines_are_kept()
    {
        LogTailMerge.Merge(Wizard, Backend, 2).Should().Be(string.Join("\n", Wizard[2], Wizard[3]));
    }

    [Fact]
    public void One_log_alone_is_shown_as_it_is()
    {
        LogTailMerge.Merge([], Backend, 200).Should().Be(string.Join("\n", Backend[0], Backend[1]));
        LogTailMerge.Merge([], [], 200).Should().BeEmpty();
    }
}
