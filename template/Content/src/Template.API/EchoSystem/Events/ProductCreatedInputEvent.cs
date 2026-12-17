using MicroserviceFramework.Mediator;

namespace Template.API.EchoSystem.Events;

/// <summary>跨服务的商品创建通知，EventId 在重试时保持不变。</summary>
/// <param name="EventId">用于消费方去重的消息标识。</param>
/// <param name="ProductId">已提交商品的 ObjectId 字符串。</param>
public record ProductCreatedInputEvent(Guid EventId, string ProductId) : Request;
