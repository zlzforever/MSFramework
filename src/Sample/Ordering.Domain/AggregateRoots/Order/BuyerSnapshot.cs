using MicroserviceFramework.Domain;

namespace Ordering.Domain.AggregateRoots.Order;

/// <summary>
/// 下单时购买人快照，保存买家标识与当时的显示名称，避免历史订单随买家改名而变化。
/// </summary>
public record BuyerSnapshot : ValueObject
{
    /// <summary>
    /// 购买人标识，来自下单时的认证会话。
    /// </summary>
    public string Id { get; init; }

    /// <summary>
    /// 下单时的购买人显示名称。
    /// </summary>
    public string Name { get; init; }

    /// <summary>
    /// 创建购买人快照。
    /// </summary>
    /// <param name="id">购买人标识，不能为空白。</param>
    /// <param name="name">下单时的显示名称，可为空。</param>
    /// <returns>不可变的购买人快照。</returns>
    /// <exception cref="ArgumentException">标识为空白时抛出。</exception>
    public static BuyerSnapshot Create(string id, string name)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        return new BuyerSnapshot { Id = id, Name = name };
    }
}
