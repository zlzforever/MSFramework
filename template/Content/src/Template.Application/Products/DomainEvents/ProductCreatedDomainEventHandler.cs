using Dapr.Client;
using MicroserviceFramework.Domain;
using Template.Application.Products.Events;
using Template.Domain.Aggregates;

namespace Template.Application.Products.DomainEvents;

/// <summary>在当前工作单元中记录集成事件，随商品一起提交。</summary>
public class ProductCreatedDomainEventHandler(DaprClient daprClient) : IDomainEventHandler<ProductCreatedEvent>
{
    /// <summary>处理商品创建事件，不执行跨进程调用或提前保存。</summary>
    public Task HandleAsync(ProductCreatedEvent @event, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(@event);
        cancellationToken.ThrowIfCancellationRequested();

        daprClient.PublishEventAsync("pubsub", ProductCreatedIntegrationEvent.Topic,
            new ProductCreatedIntegrationEvent(Guid.CreateVersion7(), @event.ProductId.ToString()), cancellationToken);
        return Task.CompletedTask;
    }
}
