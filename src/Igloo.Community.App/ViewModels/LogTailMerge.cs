using System.Globalization;

namespace Igloo.Community.App.ViewModels;

/// <summary>The last lines of the wizard's log and of the backend's log as one text, in the order they were written.</summary>
internal static class LogTailMerge
{
    private const string Stamp = "yyyy-MM-dd HH:mm:ss.fff zzz";
    // As written: the offset takes six characters, "+01:00".
    private const int StampLength = 30;

    internal static string Merge(IReadOnlyList<string> wizard, IReadOnlyList<string> backend, int maxLines)
    {
        ArgumentNullException.ThrowIfNull(wizard);
        ArgumentNullException.ThrowIfNull(backend);
        var lines = Timed(wizard, 0).Concat(Timed(backend, 1))
            .OrderBy(line => line.Time).ThenBy(line => line.Source).ThenBy(line => line.Index)
            .Select(line => line.Text).ToArray();
        return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - maxLines))).TrimStart('\r', '\n');
    }

    private static IEnumerable<(DateTimeOffset Time, int Source, int Index, string Text)> Timed(
        IReadOnlyList<string> lines, int source)
    {
        // A line without a time of its own, such as a stack trace, stays with the line before it.
        var current = lines.Select(TimeOf).FirstOrDefault(time => time is not null) ?? DateTimeOffset.MinValue;
        for (var index = 0; index < lines.Count; index++)
        {
            // The piece after a file's last line break is not a line.
            if (lines[index].AsSpan().TrimEnd('\r').IsEmpty) continue;
            current = TimeOf(lines[index]) ?? current;
            yield return (current, source, index, lines[index]);
        }
    }

    private static DateTimeOffset? TimeOf(string line) =>
        line.Length >= StampLength && DateTimeOffset.TryParseExact(line.AsSpan(0, StampLength), Stamp,
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var time) ? time : null;
}
