namespace MicroserviceFramework.Ef;

/// <summary>聚合加载的启动告警阈值。超出阈值不会截断加载路径。</summary>
public sealed class AggregateLoadOptions
{
    /// <summary>最大导航深度，根的深度为 0。</summary>
    public int MaxDepth { get; set; } = 3;

    /// <summary>最大实体节点数，含根，同一类型的不同路径分别计数。</summary>
    public int MaxNodes { get; set; } = 10;

    /// <summary>最大集合导航总数。</summary>
    public int MaxCollections { get; set; } = 5;

    /// <summary>同一父节点下的最大集合导航数。</summary>
    public int MaxSiblingCollections { get; set; } = 3;
}
