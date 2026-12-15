using System;
using System.Data;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using MicroserviceFramework.Common;
using MicroserviceFramework.DistributedLocking;
using Microsoft.Data.Sqlite;
using Xunit;

namespace MSFramework.Tests;

/// <summary>
/// 数据库租约锁引擎回归测试（SQLite 方言承载，覆盖通用 SQL 形态）。
/// 验证租约模型的完整生命周期：原子获取、互斥阻塞、主动释放、过期接管、
/// 租约丢失（被其他实例接管）事件通知、条件释放不误删他人租约、幂等 Dispose。
/// </summary>
public class DatabaseDistributedLockTests : IDisposable
{
    private readonly string _dbPath;
    private readonly DatabaseDistributedLock _lock;

    /// <summary>每用例独立的 SQLite 文件库：获取超时 2 秒，等待类用例可快速失败</summary>
    public DatabaseDistributedLockTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"msf-lease-{Guid.NewGuid():N}.db");
        _lock = new DatabaseDistributedLock(
            () => new SqliteConnection($"Data Source={_dbPath}"),
            Database.SQLite,
            acquireTimeout: TimeSpan.FromSeconds(2));
    }

    /// <summary>清理临时库文件</summary>
    public void Dispose()
    {
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var file = _dbPath + suffix;
            if (File.Exists(file))
            {
                File.Delete(file);
            }
        }
    }

    /// <summary>执行一条非查询 SQL（测试辅助：预置过期租约/模拟他人接管）</summary>
    private void Execute(string sql, params (string Name, object Value)[] parameters)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@" + name;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }

        command.ExecuteNonQuery();
    }

    /// <summary>查询锁注册表中的 holder（不存在返回 null）</summary>
    private string QueryHolder(string name)
    {
        using var connection = new SqliteConnection($"Data Source={_dbPath}");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"SELECT holder FROM {DatabaseDistributedLock.TableName} WHERE name = @name";
        var parameter = command.CreateParameter();
        parameter.ParameterName = "@name";
        parameter.Value = name;
        command.Parameters.Add(parameter);
        return command.ExecuteScalar() as string;
    }

    [Fact]
    public void Acquire_LeaseUntilInFuture_AndHolderTokenGenerated()
    {
        using var lease = _lock.Acquire("acquire-basic", TimeSpan.FromSeconds(30));

        Assert.True(lease.LeaseUntil > DateTimeOffset.UtcNow);
        Assert.False(string.IsNullOrWhiteSpace(lease.Holder));
        Assert.False(lease.IsLeaseLost);
        Assert.Equal("acquire-basic", lease.Name);
        Assert.NotEmpty(QueryHolder("acquire-basic"));
    }

    [Fact]
    public void Acquire_SecondAcquirer_TimesOutWhileHeld()
    {
        using var first = _lock.Acquire("mutual-exclusion", TimeSpan.FromSeconds(30));

        // 持锁方租约未过期：第二个获取者在获取超时内反复竞争失败，最终超时
        var exception = Assert.Throws<TimeoutException>(() =>
            _lock.Acquire("mutual-exclusion", TimeSpan.FromSeconds(30)));
        Assert.Contains("mutual-exclusion", exception.Message);
    }

    [Fact]
    public void Dispose_ReleasesImmediately_SecondAcquirerSucceeds()
    {
        var first = _lock.Acquire("release-immediate", TimeSpan.FromSeconds(30));
        first.Dispose();

        // 主动释放后立即可获取：无需等待租约过期
        using var second = _lock.Acquire("release-immediate", TimeSpan.FromSeconds(30));
        Assert.NotEqual(first.Holder, second.Holder);
    }

    [Fact]
    public void Acquire_TakesOverExpiredLeaseAtomically()
    {
        // 先走一次获取+释放，引导引擎完成建表（注册表由引擎首次使用时创建）
        using (var bootstrap = _lock.Acquire("expired", TimeSpan.FromSeconds(30)))
        {
        }

        // 预置一条已过期租约（模拟持锁实例宕机且租约到期未被续约）
        var past = DateTimeOffset.UtcNow.AddSeconds(-60).ToUnixTimeMilliseconds();
        Execute($"INSERT INTO {DatabaseDistributedLock.TableName} (name, holder, lease_until, heartbeat_at) " +
                "VALUES ('expired', 'dead-instance', @lease_until, @lease_until)",
            ("lease_until", past));

        // 过期租约被原子接管：无需等待，接管者令牌直接替换
        using var lease = _lock.Acquire("expired", TimeSpan.FromSeconds(30));

        Assert.NotEqual("dead-instance", lease.Holder);
        Assert.Equal(lease.Holder, QueryHolder("expired"));
        Assert.False(lease.IsLeaseLost);
    }

    [Fact]
    public async Task LeaseLost_EventRaised_WhenHolderTakenOverByOther()
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lease = _lock.Acquire("lease-lost", TimeSpan.FromSeconds(3));
        lease.LeaseLost += () => lost.TrySetResult();

        // 模拟其他实例接管：直接改写注册表中的 holder 令牌，
        // 本句柄的下一次续约（租期 3s → 周期 1s）按令牌条件更新未命中 → 判定租约丢失
        Execute($"UPDATE {DatabaseDistributedLock.TableName} SET holder = 'another-instance' WHERE name = 'lease-lost'");

        var completed = await Task.WhenAny(lost.Task, Task.Delay(5000));
        Assert.Same(lost.Task, completed);
        Assert.True(lease.IsLeaseLost);
        Assert.Equal("another-instance", QueryHolder("lease-lost"));

        // 丢失后 Dispose 不触发释放：不误删其他实例的租约
        lease.Dispose();
        Assert.Equal("another-instance", QueryHolder("lease-lost"));
    }

    [Fact]
    public void Dispose_IsIdempotent()
    {
        var lease = _lock.Acquire("idempotent", TimeSpan.FromSeconds(30));
        lease.Dispose();
        lease.Dispose();
        Assert.Null(QueryHolder("idempotent"));
    }

    [Fact]
    public void Acquire_NonPositiveLeaseDuration_Throws()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => _lock.Acquire("invalid", TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => _lock.Acquire("invalid", TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task ExpiredLeaseCannotBeRenewedEvenWhenHolderMatches()
    {
        using var lease = _lock.Acquire("expired-renew", TimeSpan.FromMilliseconds(600));
        Execute($"UPDATE {DatabaseDistributedLock.TableName} SET lease_until = @past WHERE name = 'expired-renew'",
            ("past", DateTimeOffset.UtcNow.AddSeconds(-1).ToUnixTimeMilliseconds()));

        var deadline = DateTime.UtcNow.AddSeconds(3);
        while (!lease.IsLeaseLost && DateTime.UtcNow < deadline)
        {
            await Task.Delay(30);
        }

        Assert.True(lease.IsLeaseLost);
    }

    [Fact]
    public async Task AcquireAsync_ContendedWaitCanBeCanceled()
    {
        using var lease = await _lock.AcquireAsync("async-cancel", TimeSpan.FromSeconds(5));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await _lock.AcquireAsync("async-cancel", TimeSpan.FromSeconds(5), cancellation.Token));
    }
}
