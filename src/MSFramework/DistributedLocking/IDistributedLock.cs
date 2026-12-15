using System;
using System.Threading;
using System.Threading.Tasks;

namespace MicroserviceFramework.DistributedLocking;

/// <summary>
/// 分布式锁抽象（租约模型）。
/// <para>
/// 互斥的载体是数据库中的一张锁注册表（持有者令牌 + 到期时间戳），而非连接/会话状态：
/// 获取即登记租约，句柄自动续约，进程崩溃后租约到期自动易主（无永久死锁）。
/// 一条池化数据库连接即可承载任意多把锁，适合大规模任务锁注册表（N 个任务单实例持有）场景。
/// </para>
/// <para>
/// 正确性边界（与强互斥原语的差异，选型前必读）：
/// </para>
/// <list type="bullet">
/// <item><description>租约到期即易主——持锁方假死（进程冻结、GC 长停顿、网络断开）超过
/// <c>leaseDuration</c> 后，互斥临时失效，原持有者仍可能执行中；
/// 需要严格互斥的短临界区请使用会话级锁（如 PG advisory lock / MySQL GET_LOCK）；</description></item>
/// <item><description>锁注册表所在数据库即互斥域（不同数据库不共享锁）；</description></item>
/// <item><description>各实例时钟需经 NTP 大致对齐（到期判断使用竞争者时钟）。</description></item>
/// </list>
/// <para>
/// 注册了实现（如 <c>UsePostgreSqlLock</c> 的数据库租约锁）则多实例互斥生效；
/// 未注册（单体部署）时调用方应直接执行动作、不加锁。
/// </para>
/// </summary>
public interface IDistributedLock
{
    /// <summary>
    /// 获取命名租约锁：以原子操作竞争登记租约，成功返回句柄；
    /// 被其他实例持有且租约未过期时按重试间隔持续竞争，直到获得 / 超时 / 取消。
    /// <para>
    /// 返回的句柄在存活期内按 <c>leaseDuration / 3</c> 周期自动续约；
    /// <see cref="IDisposable.Dispose"/> 立即释放（仅当租约仍属于本句柄）；
    /// 不 Dispose 时租约到期后自动易主（兜底，不作为设计依赖）。
    /// 同名锁不可重入：同实例再次 Acquire 同名锁会得到失败而非叠加。
    /// </para>
    /// </summary>
    /// <param name="name">锁名称，全局唯一标识（如 "app:ef-migrate:OrderingContext"）</param>
    /// <param name="leaseDuration">租期，至少一毫秒。取值需覆盖"单次续约周期内最大的正常执行时长抖动"：
    /// 过短易在持锁方短暂停顿时被接管（互斥失效），过长则崩溃后易主等待变久</param>
    /// <param name="cancellationToken">取消令牌：等待期间取消抛出 <see cref="OperationCanceledException"/></param>
    /// <returns>租约句柄，Dispose 时主动释放</returns>
    /// <exception cref="ArgumentException">name 为空白 / leaseDuration 非正值</exception>
    /// <exception cref="TimeoutException">超过实现的获取超时仍未获得锁（持锁方租约未过期）</exception>
    /// <exception cref="OperationCanceledException">外部取消令牌取消等待</exception>
    IDistributedLease Acquire(string name, TimeSpan leaseDuration, CancellationToken cancellationToken = default);

    /// <summary>异步获取租约。未实现异步获取的自定义锁会抛出 <see cref="NotSupportedException"/>。</summary>
    Task<IDistributedLease> AcquireAsync(string name, TimeSpan leaseDuration, CancellationToken cancellationToken = default)
        => Task.FromException<IDistributedLease>(new NotSupportedException("该分布式锁不支持异步获取"));
}
