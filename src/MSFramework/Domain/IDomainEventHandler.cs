using MicroserviceFramework.Mediator;

namespace MicroserviceFramework.Domain;

/// <summary>
/// 领域事件处理器，在主上下文提交前处理事件并暂存同一上下文的业务变更。
/// </summary>
/// <typeparam name="TMessage">处理器接收的具体领域事件类型。</typeparam>
/// <remarks>
/// 同 <see cref="IRequestHandler{TRequest}"/>：Mediator 按"精确事件类型"闭泛型查找，
/// 不存在变体匹配，故不做逆变（in）标注——为领域事件基类注册的 Handler 不会被派发命中
/// 处理器不得自行提交或执行不可回滚的外部副作用；任一处理器异常都会使本次事务整体失败。
/// 领域事件没有重试语义；跨进程可靠投递应采用与业务数据同事务的 Outbox（集成事件）。
/// </remarks>
public interface IDomainEventHandler<TMessage> : IRequestHandler<TMessage> where TMessage : DomainEvent;
