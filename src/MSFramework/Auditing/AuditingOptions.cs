using System;

namespace MicroserviceFramework.Auditing;

/// <summary>
/// 审计配置：决定审计是否启用，以及审计实体与业务变更由哪个 DbContext 承载。
/// <para>
/// 由 <c>UseEfAuditing&lt;TDbContext&gt;()</c> 注册（宿主也可手动注册自定义配置）；
/// 未注册（解析为 null）即审计未启用，审计过滤器与本地事件后台服务直接跳过审计流程。
/// 当前框架仅支持"审计与业务 DbContext 同事务提交"模式（决策记录见
/// docs/audit-transaction-design.md）：<see cref="ContextType"/> 必须非 null，
/// 为 null 时框架 fail-fast 拒绝（null 语义预留为未来"提交后独立写入"的非事务模式，
/// 届时按本配置分流，不改变同事务默认语义）。
/// </para>
/// <para>
/// 重复注册按 DI 最后注册者生效（与 .NET Options 惯例一致）；
/// 审计配置在启动期后不变，运行期修改无效果。
/// </para>
/// </summary>
public class AuditingOptions
{
    /// <summary>
    /// 承载审计实体与业务变更的 DbContext 类型，注册审计时必须非 null
    /// （校验点：审计过滤器与本地事件后台服务）。
    /// null 为"提交后独立写入"非事务模式的预留语义，当前 fail-fast 拒绝。
    /// </summary>
    public Type ContextType { get; set; }
}
