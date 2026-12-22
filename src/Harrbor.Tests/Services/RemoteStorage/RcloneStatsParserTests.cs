using FluentAssertions;
using Harrbor.Services.RemoteStorage;
using Xunit;

namespace Harrbor.Tests.Services.RemoteStorage;

public class RcloneStatsParserTests
{
    [Theory] // Lines printed by rclone v1.76 with --stats-one-line, and the multi-line form
    [InlineData("2026/12/21 23:00:28 NOTICE:    20.996 MiB / 60 MiB, 35%, 19.995 MiB/s, ETA 1s", 22015901, 62914560, 20966277)]
    [InlineData("2026/12/21 23:00:30 NOTICE:        60 MiB / 60 MiB, 100%, 20.497 MiB/s, ETA 0s", 62914560, 62914560, 21492662)]
    [InlineData("2026/12/21 23:00:30 NOTICE:         0 B / 0 B, -, 0 B/s, ETA -", 0, 0, 0)]
    [InlineData("Transferred:   \t   1.500 GiB / 2 GiB, 75%, 512 KiB/s, ETA 17m4s", 1610612736, 2147483648, 524288)]
    public void ParsesByteStats(string line, long bytes, long total, long speed)
    {
        RcloneStatsParser.TryParse(line, out var progress).Should().BeTrue();
        progress.BytesTransferred.Should().Be(bytes);
        progress.TotalBytes.Should().Be(total);
        ((long)progress.BytesPerSecond).Should().Be(speed);
    }

    [Theory]
    [InlineData("Transferred:            3 / 10, 30%")] // file count
    [InlineData("2026/12/21 23:00:30 INFO  : src.bin: Copied (new) to: dst.bin")]
    [InlineData("2026/12/21 23:00:27 INFO  : Starting bandwidth limiter at 20Mi Byte/s")]
    public void IgnoresOtherLines(string line) => RcloneStatsParser.TryParse(line, out _).Should().BeFalse();

    [Fact]
    public void DerivesPercentAndEta()
    {
        var progress = new TransferProgress(25, 100, 10, DateTime.UtcNow);
        progress.Percent.Should().Be(25);
        progress.EtaSeconds.Should().Be(8);
        new TransferProgress(0, 0, 0, DateTime.UtcNow).Percent.Should().BeNull();
    }
}
