using System;

namespace MicroserviceFramework.Auditing;

/// <summary>
/// 标记实体属性的审计快照为敏感信息。业务数据库中的属性值不受影响；
/// 对 JSON 属性标记时，整个属性值均被隐藏。
/// </summary>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field, Inherited = true)]
public sealed class AuditRedactAttribute : Attribute;
