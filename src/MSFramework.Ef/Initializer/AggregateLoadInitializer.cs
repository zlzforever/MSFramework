using System;
using MicroserviceFramework.Domain;
using MicroserviceFramework.Ef.Repositories;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace MicroserviceFramework.Ef.Initializer;

// 自动扫描也会发现 InitializerBase；只有启用 EF 的容器才注册诊断服务。
internal sealed class AggregateLoadInitializer(AggregateLoadDiagnostics diagnostics = null) : InitializerBase
{
    public override void Start() => diagnostics?.RunOnce();
}

internal sealed class AggregateLoadDiagnostics(IServiceScopeFactory scopeFactory, IOptions<AggregateLoadOptions> options,
    ILogger<AggregateLoadDiagnostics> logger = null)
{
    // 显式注册和自动扫描可能同时存在，同一个宿主只检查一次。
    private readonly Lazy<bool> _validated = new(() => Validate(scopeFactory, options.Value, logger));

    internal void RunOnce() => _ = _validated.Value;

    private static bool Validate(IServiceScopeFactory scopeFactory, AggregateLoadOptions limits, ILogger logger)
    {
        using var scope = scopeFactory.CreateScope();
        var factory = scope.ServiceProvider.GetRequiredService<DbContextFactory>();
        foreach (var context in factory.GetAllDbContexts())
        {
            foreach (var type in context.Model.GetEntityTypes())
            {
                ValidateSoftDelete(type);
                if (typeof(IAggregateRoot).IsAssignableFrom(type.ClrType) && !typeof(IExternalEntity).IsAssignableFrom(type.ClrType))
                {
                    Diagnose(context.GetType().Name, type, limits, logger);
                }
            }
        }

        return true;
    }

    private static void ValidateSoftDelete(IEntityType type)
    {
        foreach (var fk in type.GetDeclaredForeignKeys())
        {
            if (fk["OnSoftDelete"] is true && !typeof(IDeletion).IsAssignableFrom(type.ClrType))
            {
                throw new InvalidOperationException(
                    $"{fk.PrincipalEntityType.DisplayName()}.{fk.PrincipalToDependent?.Name} 配置了 OnSoftDelete，但从实体 {type.DisplayName()} 未实现 IDeletion，会被物理删除。");
            }
        }
    }

    private static void Diagnose(string context, IEntityType root, AggregateLoadOptions limits, ILogger logger)
    {
        var plan = AggregateLoadPlan.For(root);
        foreach (var warning in plan.Warnings)
        {
            logger?.LogWarning("{Context} 聚合 {Root}：{Warning}", context, root.DisplayName(), warning);
        }

        if (plan.Depth > limits.MaxDepth || plan.Nodes > limits.MaxNodes ||
            plan.Collections > limits.MaxCollections || plan.SiblingCollections > limits.MaxSiblingCollections)
        {
            logger?.LogWarning(
                "{Context} 聚合 {Root} 超出加载阈值：深度 {Depth}/{MaxDepth}，节点 {Nodes}/{MaxNodes}，集合 {Collections}/{MaxCollections}，同级集合 {Siblings}/{MaxSiblings}，Include 路径：{Paths}",
                context, root.DisplayName(), plan.Depth, limits.MaxDepth, plan.Nodes, limits.MaxNodes,
                plan.Collections, limits.MaxCollections, plan.SiblingCollections, limits.MaxSiblingCollections,
                string.Join(", ", plan.IncludePaths));
        }
    }
}
