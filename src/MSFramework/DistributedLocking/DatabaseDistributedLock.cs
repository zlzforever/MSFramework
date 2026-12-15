using System;
using System.Collections.Concurrent;
using System.Data.Common;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using MicroserviceFramework.Common;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MicroserviceFramework.DistributedLocking;

/// <summary>
/// 基于数据库租约表的分布式锁实现（租约模型，<see cref="IDistributedLock"/> 的默认数据库实现）。
/// <para>
/// 锁注册表为数据库中的一张表（<see cref="TableName"/>：name 主键 + holder 令牌 +
/// lease_until/heartbeat_at Unix 毫秒时间戳），首次使用时以幂等 DDL 自动建表（不经 EF 迁移，
/// 规避"首次部署时迁移互斥所需的锁表尚不存在"的自举问题）。
/// </para>
/// <para>
/// 原子性：获取走各数据库方言的单语句原子 upsert（PG/SQLite <c>ON CONFLICT ... WHERE ... RETURNING</c>、
/// MySQL <c>ON DUPLICATE KEY UPDATE</c>、SqlServer <c>MERGE</c>），
/// 并发竞争者在唯一键行锁上天然串行，不存在"同时判定过期、双双接管"的竞态；
/// 续约/释放为按 holder 令牌的条件 UPDATE/DELETE（可移植 SQL，无方言差异）。
/// </para>
/// <para>
/// 连接模型：一条任意来源的连接（池化与否均可）即可承载全部锁——获取/续约/释放都是
/// 单语句短事务，不复用会话状态，因此不需要旧会话锁方案的独立禁池连接。
/// </para>
/// <para>
/// 时钟假设：lease_until 以各实例的应用时钟写入（Unix 毫秒），过期判断由竞争者时钟执行，
/// 要求各实例时钟经 NTP 大致对齐。
/// </para>
/// </summary>
public class DatabaseDistributedLock : IDistributedLock
{
    /// <summary>锁注册表表名（基础设施表，不经 EF 迁移，首次使用时自动创建）</summary>
    public const string TableName = "system_distributed_lock";

    /// <summary>默认获取超时：持锁方租约未过期时最多等待该时长（原会话锁实现的默认值沿用）</summary>
    private static readonly TimeSpan DefaultAcquireTimeout = TimeSpan.FromSeconds(120);

    private static readonly TimeSpan RetryDelay = TimeSpan.FromMilliseconds(200);
    private const int RetryDelayJitterMilliseconds = 200;

    /// <summary>建表完成标记（进程级缓存，键为连接字符串）：DDL 幂等，每进程只需执行一次</summary>
    private static readonly ConcurrentDictionary<string, byte> TableEnsured = new();

    private readonly Func<DbConnection> _connectionFactory;
    private readonly Database _database;
    private readonly TimeSpan _acquireTimeout;
    private readonly ILogger<DatabaseDistributedLock> _logger;

    /// <summary>
    /// 初始化数据库租约锁。
    /// </summary>
    /// <param name="connectionFactory">
    /// 连接工厂：每次获取/续约/释放调用，返回新连接实例（池化连接亦可——
    /// 本实现全部使用单语句短事务，不依赖会话状态，无串锁风险）
    /// </param>
    /// <param name="database">数据库类型，决定建表与原子 upsert 的方言；支持 PostgreSQL/MySql/SQLServer/SQLite</param>
    /// <param name="acquireTimeout">获取锁的最大等待时长；非正值时使用默认 120 秒</param>
    /// <param name="logger">日志记录器；未提供时使用空日志</param>
    /// <exception cref="ArgumentNullException">connectionFactory 为 null</exception>
    /// <exception cref="NotSupportedException">数据库类型无对应方言</exception>
    public DatabaseDistributedLock(Func<DbConnection> connectionFactory, Database database,
        TimeSpan acquireTimeout = default, ILogger<DatabaseDistributedLock> logger = null)
    {
        ArgumentNullException.ThrowIfNull(connectionFactory);
        _connectionFactory = connectionFactory;
        _database = database;
        _acquireTimeout = acquireTimeout <= TimeSpan.Zero ? DefaultAcquireTimeout : acquireTimeout;
        _logger = logger ?? NullLogger<DatabaseDistributedLock>.Instance;
    }

    /// <inheritdoc />
    /// <exception cref="NotSupportedException">数据库类型无对应方言</exception>
    public IDistributedLease Acquire(string name, TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (leaseDuration < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), leaseDuration, "租期不得小于一毫秒");
        }

        cancellationToken.ThrowIfCancellationRequested();

        var holder = Guid.CreateVersion7().ToString("N");

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            // 竞争失败时先归还连接，再等待下一次重试，避免等待者占满连接池。
            using (var connection = _connectionFactory())
            {
                connection.Open();
                EnsureTable(connection);
                if (TryAcquire(connection, name, holder, leaseDuration, out var leaseUntil) &&
                    DateTimeOffset.UtcNow < leaseUntil)
                {
                    return new DatabaseDistributedLease(name, holder, leaseDuration,
                        leaseUntil, _connectionFactory, _logger);
                }
            }

            if (stopwatch.Elapsed >= _acquireTimeout)
            {
                throw new TimeoutException(
                    $"获取分布式锁 {name} 超时（等待 {_acquireTimeout.TotalSeconds:0} 秒；持锁方租约未过期）");
            }

            var delay = RetryDelay + TimeSpan.FromMilliseconds(Random.Shared.Next(0, RetryDelayJitterMilliseconds));
            Task.Delay(delay, cancellationToken).GetAwaiter().GetResult();
        }
    }

    /// <inheritdoc />
    public async Task<IDistributedLease> AcquireAsync(string name, TimeSpan leaseDuration,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (leaseDuration < TimeSpan.FromMilliseconds(1))
        {
            throw new ArgumentOutOfRangeException(nameof(leaseDuration), leaseDuration, "租期不得小于一毫秒");
        }

        var holder = Guid.CreateVersion7().ToString("N");
        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await using (var connection = _connectionFactory())
            {
                await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
                await EnsureTableAsync(connection, cancellationToken).ConfigureAwait(false);
                var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                var expiration = DateTimeOffset.FromUnixTimeMilliseconds(now + (long)leaseDuration.TotalMilliseconds);
                await using var command = CreateAcquireCommand(connection, name, holder, expiration.ToUnixTimeMilliseconds(), now);
                var result = await command.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
                if (string.Equals(result as string, holder, StringComparison.Ordinal) && DateTimeOffset.UtcNow < expiration)
                {
                    return new DatabaseDistributedLease(name, holder, leaseDuration, expiration, _connectionFactory, _logger);
                }
            }

            if (stopwatch.Elapsed >= _acquireTimeout)
            {
                throw new TimeoutException($"获取分布式锁 {name} 超时（等待 {_acquireTimeout.TotalSeconds:0} 秒；持锁方租约未过期）");
            }

            var delay = RetryDelay + TimeSpan.FromMilliseconds(Random.Shared.Next(0, RetryDelayJitterMilliseconds));
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// 原子竞争租约：无记录插入、记录已过期则接管、未过期则让过（单语句原子，方言无关竞态）。
    /// </summary>
    /// <returns>赢得锁返回 true</returns>
    private bool TryAcquire(DbConnection connection, string name, string holder, TimeSpan leaseDuration,
        out DateTimeOffset expiration)
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var leaseUntil = now + (long)leaseDuration.TotalMilliseconds;
        expiration = DateTimeOffset.FromUnixTimeMilliseconds(leaseUntil);

        using var command = CreateAcquireCommand(connection, name, holder, leaseUntil, now);
        var result = command.ExecuteScalar();
        return string.Equals(result as string, holder, StringComparison.Ordinal);
    }

    private DbCommand CreateAcquireCommand(DbConnection connection, string name, string holder, long leaseUntil, long now)
    {
        var command = connection.CreateCommand();
        command.CommandText = _database switch
        {
            // RETURNING holder：插入或接管时返回本实例令牌（= 赢得），未过期被拒则无行（null）
            Database.PostgreSQL or Database.SQLite => $"""
                                                       INSERT INTO {TableName} (name, holder, lease_until, heartbeat_at)
                                                       VALUES (@name, @holder, @lease_until, @now)
                                                       ON CONFLICT (name) DO UPDATE
                                                       SET holder = @holder, lease_until = @lease_until, heartbeat_at = @now
                                                       WHERE {TableName}.lease_until <= @now
                                                       RETURNING holder
                                                       """,
            // 不能用受影响行数判断所有权：MySQL 客户端可能报告匹配行数而不是修改行数。
            Database.MySql => $"""
                               INSERT INTO {TableName} (name, holder, lease_until, heartbeat_at)
                               VALUES (@name, @holder, @lease_until, @now)
                               ON DUPLICATE KEY UPDATE
                               holder = IF(lease_until <= @now, @holder, holder),
                                heartbeat_at = IF(lease_until <= @now, @now, heartbeat_at),
                                lease_until = IF(lease_until <= @now, @lease_until, lease_until);
                                SELECT holder FROM {TableName} WHERE name = @name;
                               """,
            // MERGE + HOLDLOCK 串行化竞争；OUTPUT inserted.holder 仅在插入/接管更新时产出（= 赢得），
            // 命中未过期分支则无输出行（null）
            Database.SQLServer => $"""
                                   MERGE {TableName} WITH (HOLDLOCK) AS t
                                   USING (SELECT @name AS name) AS s ON t.name = s.name
                                   WHEN MATCHED AND t.lease_until <= @now THEN
                                       UPDATE SET holder = @holder, lease_until = @lease_until, heartbeat_at = @now
                                   WHEN NOT MATCHED THEN
                                       INSERT (name, holder, lease_until, heartbeat_at)
                                       VALUES (@name, @holder, @lease_until, @now)
                                   OUTPUT inserted.holder;
                                   """,
            _ => throw new NotSupportedException($"数据库 {_database} 不支持数据库租约锁")
        };
        BindLockParameters(command, name, holder, leaseUntil, now);

        return command;
    }

    /// <summary>
    /// 幂等建表（首次使用时创建锁注册表）。进程级缓存避免每次 Acquire 执行 DDL；
    /// 建表语句均为幂等形态（IF NOT EXISTS / OBJECT_ID 检查），并发首用不会重复建表。
    /// </summary>
    private void EnsureTable(DbConnection connection)
    {
        var cacheKey = connection.ConnectionString;
        if (TableEnsured.ContainsKey(cacheKey))
        {
            return;
        }

        using var command = CreateTableCommand(connection);
        command.ExecuteNonQuery();
        TableEnsured.TryAdd(cacheKey, 0);
    }

    private async Task EnsureTableAsync(DbConnection connection, CancellationToken cancellationToken)
    {
        var cacheKey = connection.ConnectionString;
        if (TableEnsured.ContainsKey(cacheKey))
        {
            return;
        }

        using var command = CreateTableCommand(connection);
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        TableEnsured.TryAdd(cacheKey, 0);
    }

    private DbCommand CreateTableCommand(DbConnection connection)
    {
        var command = connection.CreateCommand();
        command.CommandText = _database switch
        {
            Database.PostgreSQL => $"""
                                    CREATE TABLE IF NOT EXISTS {TableName} (
                                        name varchar(100) NOT NULL PRIMARY KEY,
                                        holder varchar(64) NOT NULL,
                                        lease_until bigint NOT NULL,
                                        heartbeat_at bigint NOT NULL
                                    )
                                    """,
            Database.SQLite => $"""
                                CREATE TABLE IF NOT EXISTS {TableName} (
                                    name varchar(100) NOT NULL PRIMARY KEY,
                                    holder varchar(64) NOT NULL,
                                    lease_until bigint NOT NULL,
                                    heartbeat_at bigint NOT NULL
                                )
                                """,
            Database.MySql => $"""
                               CREATE TABLE IF NOT EXISTS {TableName} (
                                   name varchar(100) NOT NULL PRIMARY KEY,
                                   holder varchar(64) NOT NULL,
                                   lease_until bigint NOT NULL,
                                   heartbeat_at bigint NOT NULL
                               ) ENGINE=InnoDB
                               """,
            Database.SQLServer => $"""
                                   IF OBJECT_ID(N'dbo.{TableName}', N'U') IS NULL
                                       CREATE TABLE dbo.{TableName} (
                                           name nvarchar(100) NOT NULL PRIMARY KEY,
                                           holder nvarchar(64) NOT NULL,
                                           lease_until bigint NOT NULL,
                                           heartbeat_at bigint NOT NULL
                                       );
                                   """,
            _ => throw new NotSupportedException($"数据库 {_database} 不支持数据库租约锁")
        };
        return command;
    }

    /// <summary>绑定 name/holder/lease_until/now 四个公共参数</summary>
    private static void BindLockParameters(DbCommand command, string name, string holder, long leaseUntil, long now)
    {
        foreach (var (parameterName, value) in new (string ParameterName, object Value)[]
                 {
                     ("name", name), ("holder", holder), ("lease_until", leaseUntil), ("now", now)
                 })
        {
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@" + parameterName;
            parameter.Value = value;
            command.Parameters.Add(parameter);
        }
    }

    /// <summary>续约（可移植 SQL）：按持有者令牌条件延长租期，未命中（0 行）即租约已丢失</summary>
    private static int ExecuteRenew(DbConnection connection, string name, string holder, long leaseUntil)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"""
                               UPDATE {TableName}
                               SET lease_until = @lease_until, heartbeat_at = @now
                               WHERE name = @name AND holder = @holder AND lease_until > @now
                               """;
        BindLockParameters(command, name, holder, leaseUntil, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return command.ExecuteNonQuery();
    }

    /// <summary>释放（可移植 SQL）：按持有者令牌条件删除——令牌校验保证不会误删其他实例的租约</summary>
    private static int ExecuteRelease(DbConnection connection, string name, string holder)
    {
        using var command = connection.CreateCommand();
        command.CommandText = $"DELETE FROM {TableName} WHERE name = @name AND holder = @holder";
        BindLockParameters(command, name, holder, 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        return command.ExecuteNonQuery();
    }

    /// <summary>
    /// 租约句柄：按租期 1/3 周期自动续约（后台线程），丢失即标记并停止续约；
    /// Dispose 停止续约并按令牌条件释放；所有路径幂等、线程安全。
    /// </summary>
    private sealed class DatabaseDistributedLease : IDistributedLease
    {
        private readonly Func<DbConnection> _connectionFactory;
        private readonly TimeSpan _leaseDuration;
        private readonly ILogger<DatabaseDistributedLock> _logger;

        private long _leaseUntilMs;
        private int _lost;
        private int _disposed;
        private int _renewing;

        private readonly Timer _timer;

        public string Name { get; }
        public string Holder { get; }

        public DateTimeOffset LeaseUntil => DateTimeOffset.FromUnixTimeMilliseconds(Volatile.Read(ref _leaseUntilMs));

        public bool IsLeaseLost
        {
            get
            {
                if (Volatile.Read(ref _disposed) == 0 && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= Volatile.Read(ref _leaseUntilMs))
                {
                    MarkLost();
                }

                return Volatile.Read(ref _lost) != 0;
            }
        }

        public event Action LeaseLost;

        public DatabaseDistributedLease(string name, string holder, TimeSpan leaseDuration,
            DateTimeOffset leaseUntil, Func<DbConnection> connectionFactory,
            ILogger<DatabaseDistributedLock> logger)
        {
            Name = name;
            Holder = holder;
            _connectionFactory = connectionFactory;
            _leaseDuration = leaseDuration;
            _logger = logger ?? NullLogger<DatabaseDistributedLock>.Instance;
            _leaseUntilMs = leaseUntil.ToUnixTimeMilliseconds();

            // 续约周期 = 租期 / 3（下限 50ms）：正常路径下租约到期前至少有两次续约机会，
            // 单次续约失败（网络抖动）不会导致易主
            var interval = TimeSpan.FromMilliseconds(Math.Max(50, leaseDuration.TotalMilliseconds / 3));
            _timer = new Timer(RenewOnTimer, null, interval, interval);
        }

        /// <summary>后台续约循环：续约成功刷新到期时间；未命中（0 行）即租约丢失；异常按瞬时故障重试</summary>
        private void RenewOnTimer(object state)
        {
            if (Volatile.Read(ref _disposed) != 0 || IsLeaseLost)
            {
                return;
            }

            if (Interlocked.Exchange(ref _renewing, 1) != 0)
            {
                return; // 上一次续约尚未完成（数据库变慢），跳过本周期，避免并发续约堆积
            }

            try
            {
                using var connection = _connectionFactory();
                connection.Open();
                var until = DateTimeOffset.UtcNow + _leaseDuration;
                var rows = ExecuteRenew(connection, Name, Holder, until.ToUnixTimeMilliseconds());
                if (IsLeaseLost)
                {
                    return;
                }
                if (rows > 0)
                {
                    if (Volatile.Read(ref _disposed) != 0)
                    {
                        // 续约期间句柄已被 Dispose：尽力释放本次续上的租约，避免遗留孤儿租约
                        TryRelease();
                        return;
                    }

                    Volatile.Write(ref _leaseUntilMs, until.ToUnixTimeMilliseconds());
                    return;
                }

                // 续约未命中（0 行）：租约已到期被其他实例接管或被删除——互斥保护已失效
                MarkLost();
            }
            catch (Exception ex)
            {
                // 瞬时故障（网络抖动、主从切换）记告警并等待下一周期重试；
                // 租约模型固有风险：连续失败超过一个租期后，租约将被其他实例接管
                _logger.LogWarning(ex, "分布式锁租约续约失败，将在下一周期重试: {LockName}", Name);
            }
            finally
            {
                Volatile.Write(ref _renewing, 0);
            }
        }

        /// <summary>标记租约丢失：停止续约，通知订阅方（回调异常不影响通知链路）</summary>
        private void MarkLost()
        {
            if (Interlocked.Exchange(ref _lost, 1) != 0)
            {
                return;
            }

            try
            {
                _timer.Change(Timeout.Infinite, Timeout.Infinite);
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            _logger.LogWarning("分布式锁租约已丢失（被其他实例接管或已删除），句柄失效: {LockName}", Name);
            var handler = LeaseLost;
            if (handler == null)
            {
                return;
            }

            try
            {
                handler();
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "分布式锁 LeaseLost 回调执行失败: {LockName}", Name);
            }
        }

        /// <summary>
        /// 停止续约并立即释放。幂等；租约已丢失时跳过释放（行归属已变更，
        /// 按 holder 令牌的条件删除本身就不会命中，直接跳过省一次连接开销）。
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            _timer.Change(Timeout.Infinite, Timeout.Infinite);
            _timer.Dispose();

            if (Volatile.Read(ref _lost) != 0)
            {
                return;
            }

            try
            {
                TryRelease();
            }
            catch (Exception ex)
            {
                // 释放失败只告警：租约将在到期后自动易主，不会永久死锁
                _logger.LogWarning(ex, "分布式锁租约主动释放失败，将在到期后自动易主: {LockName}", Name);
            }
        }

        /// <summary>按令牌条件释放；未命中（0 行）说明租约已被接管，告警而非错误</summary>
        private void TryRelease()
        {
            using var connection = _connectionFactory();
            connection.Open();
            var rows = ExecuteRelease(connection, Name, Holder);
            if (rows == 0)
            {
                _logger.LogWarning("分布式锁租约释放未命中（可能已过期被其他实例接管）: {LockName}", Name);
            }
        }
    }
}
