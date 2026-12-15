# 审计实体属性脱敏

实体属性使用 `MicroserviceFramework.Auditing.AuditRedactAttribute` 显式标记：

```csharp
using MicroserviceFramework.Auditing;

public class Account
{
    [AuditRedact]
    public string Credential { get; set; }
}
```

EF 收集审计快照时，标记属性的非空旧值和新值替换为 `[REDACTED]`，空值仍为 `null`；标记的主键在审计 `EntityId` 中也被遮蔽。业务实体和业务表中的值不变。JSON 列应标记整个映射属性，标记后整个值均被遮蔽。

必须逐个标记敏感属性：目前没有基于属性名称的自动识别、局部遮蔽或 JSON 内部字段识别。审计生成时会读取并比较原始值，其他日志、历史审计记录和未标记字段不受此机制保护。URL 查询参数另有独立的脱敏逻辑。

收集阶段依据 EF 属性元数据应用标记；业务属性的 ValueConverter 会改变业务持久化值，不适合用于审计脱敏。
