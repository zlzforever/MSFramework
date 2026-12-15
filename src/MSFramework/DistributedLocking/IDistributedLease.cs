using System;

namespace MicroserviceFramework.DistributedLocking;

/// <summary>
/// 分布式锁租约句柄：表示本实例对命名锁的一次持有。
/// <para>
/// 租约语义（与传统的"会话锁/看门狗锁"不同）：
/// </para>
/// <list type="bullet">
/// <item><description>获取时以原子操作登记"持有者令牌 + 租期"，持锁方按周期自动续约；</description></item>
/// <item><description>持锁进程存活则锁持续有效；进程崩溃后停止续约，租约到期自动易主
/// （最长 <c>leaseDuration</c> 内的临时互斥空窗，无永久死锁）；</description></item>
/// <item><description>主动调用 <see cref="IDisposable.Dispose"/> 立即释放（仅当租约仍属于本句柄时），无需等待过期；</description></item>
/// <item><description>租约被其他实例接管或删除后，句柄通过 <see cref="LeaseLost"/> 事件与
/// <see cref="IsLeaseLost"/> 告知——临界区内的业务应据此中止，避免在失去互斥保护后继续执行。</description></item>
/// </list>
/// </summary>
public interface IDistributedLease : IDisposable
{
    /// <summary>锁名称（全局唯一标识，如 "app:ef-migrate:OrderingContext"）</summary>
    string Name { get; }

    /// <summary>本句条的持有者令牌（每次 Acquire 生成唯一令牌，用于续约与条件释放的所有权校验）</summary>
    string Holder { get; }

    /// <summary>
    /// 当前租约到期时间（UTC，最近一次续约后的值）。
    /// 仅供可观测性/告警使用：正常情况下续约会持续推迟该值，不应据此判断互斥有效性
    /// </summary>
    DateTimeOffset LeaseUntil { get; }

    /// <summary>
    /// 租约是否已丢失（续约未命中或本地已确认的租期到期）。
    /// 丢失后句柄不再续约，Dispose 也不会释放（避免误删其他持有者的租约）
    /// </summary>
    bool IsLeaseLost { get; }

    /// <summary>
    /// 租约丢失事件。可由后台续约线程或检查 <see cref="IsLeaseLost"/> 的线程触发，
    /// 订阅方应保证回调线程安全、不抛异常、不执行长阻塞操作
    /// </summary>
    event Action LeaseLost;
}
