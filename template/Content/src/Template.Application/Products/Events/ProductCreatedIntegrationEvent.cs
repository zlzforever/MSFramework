using MicroserviceFramework.Mediator;

namespace Template.Application.Products.Events;

/// <summary>跨服务的商品创建通知，EventId 在重试时保持不变。</summary>
/// <param name="EventId">用于消费方去重的消息标识。</param>
/// <param name="ProductId">已提交商品的 ObjectId 字符串。</param>
public record ProductCreatedIntegrationEvent(Guid EventId, string ProductId) : Request
{
    /// <summary>
    ///
    /// </summary>
    public const string Topic = "ProductCreated";
}
