using System;
using MicroserviceFramework.Common;
using MicroserviceFramework.DistributedLocking;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace MicroserviceFramework.Ef.PostgreSql;

/// <summary>
/// PostgreSQL 分布式锁的依赖注入扩展方法。
/// </summary>
public static class PostgreSqlDistributedLockExtensions
{
    /// <summary>
    /// 注册数据库租约锁（租约模型）实现 <see cref="IDistributedLock"/>，连接指向 PostgreSQL 主库。
    /// <para>
    /// 锁注册表为主库中的 <c>system_distributed_lock</c> 表，首次使用时自动建表（幂等 DDL，不经 EF 迁移）；
    /// 获取后按租期自动续约，进程崩溃后租约到期自动易主，无永久死锁；
    /// 一条池化连接即可承载任意多把锁，适合迁移互斥与大规模任务锁注册表。
    /// 使用前应确认连接字符串指向迁移目标数据库，并已注册日志服务。
    /// </para>
    /// </summary>
    /// <param name="builder">框架构建器，不能为 null。</param>
    /// <param name="connectionString">PostgreSQL 连接字符串，不能为空白；连接池按需启用（本实现均为单语句短事务，池化安全）。</param>
    /// <param name="acquireTimeout">获取锁的最大等待时长（持锁方租约未过期时的阻塞上限）；未指定时使用实现默认 120 秒。</param>
    /// <returns>框架构建器。</returns>
    /// <exception cref="ArgumentNullException">builder 为 null。</exception>
    /// <exception cref="ArgumentException">connectionString 为空白。</exception>
    public static MicroserviceFrameworkBuilder UsePostgreSqlLock(this MicroserviceFrameworkBuilder builder,
        string connectionString, TimeSpan? acquireTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        builder.Services.TryAddSingleton<IDistributedLock>(provider => new DatabaseDistributedLock(
            () => new NpgsqlConnection(connectionString),
            Database.PostgreSQL,
            acquireTimeout ?? TimeSpan.Zero,
            provider.GetService<ILogger<DatabaseDistributedLock>>()));
        return builder;
    }
}
