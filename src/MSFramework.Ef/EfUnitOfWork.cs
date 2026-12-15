using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MicroserviceFramework.Domain;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace MicroserviceFramework.Ef;

/// <summary>
/// 工作单元管理器
/// </summary>
internal class EfUnitOfWork : IUnitOfWork
{
    private readonly DbContextFactory _dbContextFactory;
    private readonly ILogger<EfUnitOfWork> _logger;

    /// <summary>
    /// 初始化工作单元管理器
    /// </summary>
    /// <param name="dbContextFactory">解析当前作用域数据库上下文的工厂，不能为 null。</param>
    /// <param name="logger">用于记录非主上下文变更的日志；未配置时使用空日志。</param>
    public EfUnitOfWork(DbContextFactory dbContextFactory, ILogger<EfUnitOfWork> logger = null)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger ?? NullLogger<EfUnitOfWork>.Instance;
    }

    /// <summary>
    /// 所有可写上下文保存完成后调用
    /// </summary>
    public event Func<CancellationToken, ValueTask> SavedChanges;

    /// <summary>
    /// 提交可写上下文的全部待提交变更，全部保存成功后触发 <see cref="SavedChanges"/> 回调。
    /// <para>
    /// 事务模型约定：主上下文（<see cref="DbContextSettings.IsPrimary"/> 为 true 的第一个；
    /// 均未显式配置时回退为第一个）始终保存；非主上下文默认只读，只有显式设置
    /// <see cref="DbContextSettings.IsWritable"/> 才会被保存。未开启写标记的上下文即使有变更，
    /// 也不会被本方法提交，保存后记录警告并随请求结束被丢弃。
    /// </para>
    /// <para>
    /// 多个可写上下文按“主上下文优先、其余发现顺序”依次保存，每个上下文各自使用独立事务，
    /// 不能保证跨数据库原子提交；第一个成功后第二个失败会产生部分提交。需要最终一致时请使用
    /// 领域事件/集成事件、CAP 本地消息表（Outbox）或 Saga 补偿流程。
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>表示异步操作的任务</returns>
    /// <exception cref="MicroserviceFrameworkException">有多个上下文被显式标记为主上下文（配置矛盾）时抛出</exception>
    public async Task SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        // 主上下文判定与读写分类单次遍历完成（替代原"判定一遍 + 可写过滤一遍 + 保存后全量 Contains 一遍"）：
        // 显式 IsPrimary 必须唯一（发现第二个即抛异常，避免提交目标静默错位）；
        // 均未显式配置时回退第一个上下文（GetAllDbContexts = 实体配置发现顺序），与
        // <see cref="Initializer.EntityFrameworkInitializerBase"/> 的迁移目标回退保持同一来源，
        // 避免多上下文应用中"迁移落到 A 库、业务提交写到 B 库"的 schema 错位。
        // 每个上下文只取一次 DbContextSettings，供 IsPrimary/IsWritable 两个判定共用
        DbContextBase primaryContext = null;
        DbContextBase firstContext = null;
        var writableContexts = new List<DbContextBase>();
        var readOnlyContexts = new List<DbContextBase>();
        foreach (var context in _dbContextFactory.GetAllDbContexts())
        {
            firstContext ??= context;
            var settings = context.Settings;
            if (settings is { IsPrimary: true })
            {
                if (primaryContext != null)
                {
                    throw new MicroserviceFrameworkException(
                        $"有多个数据库上下文被标记为主（可写）上下文：" +
                        $"{primaryContext.GetType().FullName} 与 {context.GetType().FullName}。" +
                        "主上下文必须唯一，请检查 DbContexts 配置的 IsPrimary");
                }

                primaryContext = context;
                continue;
            }

            if (settings is { IsWritable: true })
            {
                writableContexts.Add(context);
            }
            else
            {
                readOnlyContexts.Add(context);
            }
        }

        if (firstContext == null)
        {
            // 无已注册上下文：没有保存动作，也不触发 SavedChanges 回调——
            // "没有保存"不应被通知为"保存完成"
            return;
        }

        // 回退主上下文（未显式配置 IsPrimary）取第一个上下文；若它此前因 IsWritable 被归入
        // 可写列表、或因无配置被归入只读列表，须移出——主上下文始终保存且仅保存一次
        if (primaryContext == null)
        {
            primaryContext = firstContext;
            writableContexts.Remove(primaryContext);
            readOnlyContexts.Remove(primaryContext);
        }

        // 主上下文始终保存且排第一，其余可写上下文按发现顺序依次保存；
        // 各上下文各自使用独立事务，不能保证跨数据库原子提交（见类注释）
        writableContexts.Insert(0, primaryContext);
        if (writableContexts.Count > 1)
        {
            _logger.LogWarning(
                "工作单元将依次保存 {ContextCount} 个可写上下文；各上下文使用独立事务，不能保证跨库原子提交",
                writableContexts.Count);
        }

        foreach (var context in writableContexts)
        {
            await context.SaveChangesAsync(cancellationToken);
        }

        // 只读上下文的未提交变更告警必须在保存之后检查：主上下文保存期间派发的领域事件
        // Handler 可能向只读上下文写入变更，保存前检查会漏报；这些变更未设置 IsWritable=true，
        // 按只读约定不会由工作单元保存，随请求结束被丢弃
        foreach (var context in readOnlyContexts)
        {
            if (context.ChangeTracker.HasChanges())
            {
                _logger.LogWarning(
                    "数据库上下文 {DbContextType} 存在未提交变更；未设置 IsWritable=true，按只读约定不会由工作单元保存",
                    context.GetType().FullName);
            }
        }

        // 提交成功后触发回调（典型用法：领域事件 Handler 在派发时订阅，提交后发布集成事件）
        if (SavedChanges == null)
        {
            return;
        }

        var callbacks = SavedChanges.GetInvocationList()
            .Cast<Func<CancellationToken, ValueTask>>()
            .ToArray();

        foreach (var callback in callbacks)
        {
            // 回调异常分流（设计决策，勿在后续 review 中重复提出）：
            // 执行到此意味着所有可写上下文提交已成功、数据已落库不可撤销；
            // 回调（如 Dapr pubsub 发布集成事件）失败只记告警，不把已成功的提交
            // 翻转成 500——否则客户端按"失败重试"处理会造成重复业务提交。
            // 集成事件按"异步不管"语义由对账/补发兜底；不允许丢失的场景应改用
            // CAP 本地消息表（Outbox）而非依赖本回调。
            try
            {
                await callback(cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "SavedChanges 回调执行失败（业务数据已提交，集成事件需对账补发）");
            }
        }
    }

    public void Dispose()
    {
        SavedChanges = null;
    }
}
