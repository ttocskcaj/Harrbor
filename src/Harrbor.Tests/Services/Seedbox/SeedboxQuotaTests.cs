using FakeItEasy;
using FluentAssertions;
using Harrbor.Configuration;
using Harrbor.Services.Seedbox;
using Microsoft.Extensions.Options;
using Xunit;

namespace Harrbor.Tests.Services.Seedbox;

public class SeedboxQuotaTests
{
    [Fact]
    public async Task Quota_IsReadAgainAfter24Hours()
    {
        var ct = TestContext.Current.CancellationToken;
        var swizzin = A.Fake<ISwizzinClient>();
        A.CallTo(() => swizzin.GetDiskQuotaAsync(A<CancellationToken>._)).Returns(new QuotaUsage(1, 2, 1, 50));
        var now = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var time = A.Fake<TimeProvider>();
        A.CallTo(() => time.GetUtcNow()).ReturnsLazily(() => now);
        using var service = new SeedboxQuotaService(swizzin, Options.Create(new SeedboxOptions { SwizzinUrl = "https://seedbox.example.com" }), time);

        await service.GetDiskAsync(false, ct);
        now = now.AddHours(24).AddSeconds(-1);
        await service.GetDiskAsync(false, ct);
        A.CallTo(() => swizzin.GetDiskQuotaAsync(A<CancellationToken>._)).MustHaveHappenedOnceExactly();

        now = now.AddSeconds(1);
        (await service.GetDiskAsync(false, ct)).ReadAtUtc.Should().Be(now.UtcDateTime);
        A.CallTo(() => swizzin.GetDiskQuotaAsync(A<CancellationToken>._)).MustHaveHappenedTwiceExactly();
    }
}
