using FakeItEasy;
using FluentAssertions;
using Harrbor.Services.RemoteStorage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Harrbor.Tests.Services;

public class RemoteStorageMonitorTests
{
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly IRemoteStorageService _remote = A.Fake<IRemoteStorageService>();

    private RemoteStorageMonitor Create() => new(
        new ServiceCollection().AddSingleton(_remote).BuildServiceProvider().GetRequiredService<IServiceScopeFactory>(),
        TimeProvider.System, NullLogger<RemoteStorageMonitor>.Instance);

    [Fact]
    public async Task GetLast_WaitsForTheFirstCheck_ThenAnswersWithoutTestingAgain()
    {
        var answer = new TaskCompletionSource<RemoteStorageConnectionResult>();
        A.CallTo(() => _remote.TestConnectionAsync(A<CancellationToken>._)).Returns(answer.Task);
        using var monitor = Create();

        var first = monitor.GetLastAsync(_ct);
        await monitor.StartAsync(_ct);
        first.IsCompleted.Should().BeFalse();
        answer.SetResult(new RemoteStorageConnectionResult(true));

        var check = await first;
        check.Problem.Should().BeNull();
        (await monitor.GetLastAsync(_ct)).Should().BeSameAs(check);
        A.CallTo(() => _remote.TestConnectionAsync(A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        await monitor.StopAsync(_ct);
    }

    [Fact]
    public async Task Check_KeepsAnExceptionAsTheProblem()
    {
        A.CallTo(() => _remote.TestConnectionAsync(A<CancellationToken>._)).Throws(new InvalidOperationException("no rclone"));
        using var monitor = Create();

        await monitor.CheckAsync(_ct);

        (await monitor.GetLastAsync(_ct)).Problem.Should().Be("no rclone");
    }
}
