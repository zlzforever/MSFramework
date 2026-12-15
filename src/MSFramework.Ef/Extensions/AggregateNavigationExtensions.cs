using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace MicroserviceFramework.Ef.Extensions;

/// <summary>配置仓储自动加载的聚合边界。</summary>
public static class AggregateNavigationExtensions
{
    internal const string Excluded = "MSFramework:ExcludeFromAggregate";

    /// <summary>从仓储递归加载和删除完整性检查中排除此导航及其子树，不改变 EF 级联配置。</summary>
    public static NavigationBuilder ExcludeFromAggregate(this NavigationBuilder builder)
        => builder.HasAnnotation(Excluded, true);
}
