using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MicroserviceFramework.DistributedLocking;
using MicroserviceFramework.Ef.Initializer;
using Xunit;

namespace MSFramework.Tests;

public class MigrationLeaseTests
{
    [Fact]
    public void LostBeforePendingCheck_DoesNotRunMigration()
    {
        var lease = new TestLease();
        lease.Lose();
        Assert.Throws<InvalidOperationException>(() => EntityFrameworkInitializerBase.RunGuardedMigration(
            lease, () => throw new Exception("must not query"), _ => throw new Exception("must not migrate")));
        Assert.Equal(0, lease.Subscribers);
    }

    [Fact]
    public void LostDuringPendingCheck_DoesNotRunMigration()
    {
        var lease = new TestLease();
        Assert.Throws<InvalidOperationException>(() => EntityFrameworkInitializerBase.RunGuardedMigration(
            lease, () => { lease.Lose(); return ["migration"]; }, _ => throw new Exception("must not migrate")));
        Assert.Equal(0, lease.Subscribers);
    }

    [Fact]
    public async Task LostDuringMigration_CancelsTokenAndFails()
    {
        var lease = new TestLease();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var run = Task.Run(() => EntityFrameworkInitializerBase.RunGuardedMigration(lease, () => ["migration"], async token =>
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }));
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        lease.Lose();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await run.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(0, lease.Subscribers);
    }

    [Fact]
    public void DriverIgnoringCancellation_IsDetectedAfterReturn()
    {
        var lease = new TestLease();
        Assert.Throws<InvalidOperationException>(() => EntityFrameworkInitializerBase.RunGuardedMigration(
            lease, () => ["migration"], token =>
            {
                lease.Lose();
                Assert.True(token.IsCancellationRequested);
                return Task.CompletedTask;
            }));
        Assert.Equal(0, lease.Subscribers);
    }

    [Fact]
    public void LossNotification_IsHonoredEvenIfLeaseStateIsStale()
    {
        var lease = new TestLease();
        Assert.Throws<InvalidOperationException>(() => EntityFrameworkInitializerBase.RunGuardedMigration(
            lease, () => ["migration"], _ =>
            {
                lease.NotifyLoss();
                return Task.CompletedTask;
            }));
        Assert.Equal(0, lease.Subscribers);
    }

    [Fact]
    public void ValidLease_RunsMigration()
    {
        var lease = new TestLease();
        var ran = false;
        var result = EntityFrameworkInitializerBase.RunGuardedMigration(lease, () => ["migration"], _ =>
        {
            ran = true;
            return Task.CompletedTask;
        });
        Assert.True(ran);
        Assert.Equal(new List<string> { "migration" }, result);
        Assert.Equal(0, lease.Subscribers);
    }

    private sealed class TestLease : IDistributedLease
    {
        private Action _lost;
        public string Name => "test";
        public string Holder => "holder";
        public DateTimeOffset LeaseUntil => DateTimeOffset.MaxValue;
        public bool IsLeaseLost { get; private set; }
        public int Subscribers => _lost?.GetInvocationList().Length ?? 0;
        public event Action LeaseLost { add => _lost += value; remove => _lost -= value; }
        public void Lose() { IsLeaseLost = true; _lost?.Invoke(); }
        public void NotifyLoss() => _lost?.Invoke();
        public void Dispose() { }
    }
}
