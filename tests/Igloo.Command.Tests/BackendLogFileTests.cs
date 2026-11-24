using System.Globalization;
using System.Text.RegularExpressions;
using Igloo.Core.Host;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Igloo.Command.Tests;

public sealed partial class BackendLogFileTests
{
    [GeneratedRegex(@"^\d{4}-\d\d-\d\d \d\d:\d\d:\d\d\.\d{3} [+-]\d\d:\d\d \[(INF|ERR)\] Igloo\.Preflight\.Sample: ")]
    private static partial Regex StampedLine();

    [Fact]
    public void The_backend_writes_its_lines_beside_the_wizards_in_the_same_form()
    {
        var directory = Path.Join(Path.GetTempPath(), "igloo-backend-log-" + Guid.NewGuid().ToString("N"));
        try
        {
            using (var provider = new BackendLogFileProvider(directory))
            {
                var logger = provider.CreateLogger("Igloo.Preflight.Sample");
                var stopped = new InvalidOperationException("stopped");
                logger.LogInformation("Windows gives up 0 MiB");
                logger.LogError(stopped, "Preparation failed");
            }

            var file = Assert.Single(Directory.GetFiles(directory));
            Assert.Equal("igloo-cli-" + DateTimeOffset.Now.ToString("yyyyMMdd", CultureInfo.InvariantCulture) + ".log",
                Path.GetFileName(file));
            var lines = File.ReadAllLines(file);
            Assert.Matches(StampedLine(), lines[0]);
            Assert.EndsWith("Windows gives up 0 MiB", lines[0], StringComparison.Ordinal);
            Assert.Matches(StampedLine(), lines[1]);
            Assert.Equal("System.InvalidOperationException: stopped", lines[2]);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }
}
