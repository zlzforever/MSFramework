using MicroserviceFramework.Mediator;

namespace MicroserviceFramework.Domain;

/// <summary>
/// 领域事件，由中介者在主 DbContext 保存之前分发到应用层处理器。
/// 处理器必须使用同一主上下文暂存数据库变更，由本次 SaveChanges 统一提交；
/// 不得自行提交或执行不能随数据库回滚的外部副作用。
/// 任一处理器抛异常或保存失败都会使本次事务整体回滚；领域事件没有重试语义，
/// 跨进程可靠投递应使用集成事件（如 Outbox），而不是复用领域事件。
/// </summary>
public abstract record DomainEvent : Request;
