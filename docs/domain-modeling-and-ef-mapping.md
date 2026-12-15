# 聚合建模与 EF Core 映射指南

> 适用范围：使用本框架进行 DDD 领域建模，并需要把领域对象映射到 EF Core 的项目。
>
> 本文的核心规则只有两条：
>
> 1. **聚合之间只使用 Id 引用**（单个 Id，或多个 Id 的关联表）。
> 2. **需要历史值时使用快照**，快照随聚合持久化。
>
> 不建议在写模型里为其它聚合配置可变导航，也不建议用 `Include`/`AutoInclude` 把其它聚合加载进来。

## 0. 结论速查

| 领域语义 | 持久化什么 | EF 映射 | 是否有独立仓储 |
|---|---|---|---|
| 值对象（单个） | 随宿主保存 | `OwnsOne` 或 `UseJson` | 否 |
| 值对象（集合） | 随宿主保存 | `OwnsMany` 或 `UseJson` | 否 |
| 聚合内实体 | 实体本身（有 Id） | `HasOne` / `HasMany` 普通实体 | 否，通过聚合根访问 |
| 聚合根 | 实体本身 | 独立实体配置 + `DbSet` | 是 |
| 其它聚合的引用 | 只存对方 Id | 标量 Id；不配导航 | 对方聚合有自己的仓储 |
| 其它聚合的多个引用 | 关联表/Id 集合 | 聚合内关联实体或 JSON Id 集合 | 否 |
| 历史快照 | 快照字段随聚合保存 | `OwnsOne` / `OwnsMany` / `UseJson` | 否 |
| 外部只读实体 | 不迁移，只读 | `IExternalEntity` | 否 |

一句话：

> **`Owns` 表示“没有独立身份和生命周期”，不是表示“属于聚合”。聚合内实体可以有 Id，仍然用普通实体映射。**

---

## 1. 先分清五个概念

| 概念 | 有独立身份 | 生命周期 | 访问方式 | EF 映射 | 例子 |
|---|---|---|---|---|---|
| 值对象 | 无 | 随宿主 | 只能通过宿主访问 | `OwnsOne`、`OwnsMany`、`UseJson` | `Address`、`Money`、`Product` 快照 |
| 聚合内实体 | 有 | 随聚合根 | 通过聚合根访问 | 普通实体 + `HasOne`/`HasMany` | `OrderItem` |
| 聚合根 | 有 | 独立 | 仓储 / `DbSet` | 独立实体配置 + `DbSet` | `Order` |
| 其它聚合的引用 | 对方有 | 对方独立 | 只存 Id；需要时单独查询 | 标量 Id；不配导航 | `Order.BuyerId` |
| 外部只读实体 | 有 | 外部系统 | 独立只读查询 | `IExternalEntity`，不参与迁移 | `UserInfo` |

### 1.1 最容易混淆的一点

`OrderItem` 属于 `Order` 聚合，但它有 `Id`、可以软删除、可以审计，所以它是**聚合内实体**：

```csharp
public class OrderItem : DeletionEntity<string>
{
    // Id 继承自 DeletionEntity<string>
    public string OrderId { get; }
    public Order Order { get; }
    public Product Product { get; }
}
```

它不应该用 `OwnsMany`，而应该用普通实体关系：

```csharp
builder.HasMany(o => o.Items)
    .WithOne(i => i.Order)
    .OnSoftDelete();
```

`OwnsMany` 的语义是：子对象没有独立身份，离开宿主就没有意义，不能单独查询，也不应该有独立仓储。它不是因为“数量多”或“属于聚合”才使用。

---

## 2. 判断流程

拿到一个对象，按顺序问：

```text
这个对象是外部系统的只读表吗？
├─ 是 → IExternalEntity（独立查询，不作为聚合导航）
└─ 否
   ├─ 它有独立身份吗？
   │  ├─ 否 → 值对象
   │  │  ├─ 单个对象 → OwnsOne（或 UseJson）
   │  │  └─ 对象集合 → OwnsMany（或 UseJson）
   │  └─ 是 → 实体
   │     ├─ 它需要独立仓储、独立事务、独立查询入口吗？
   │     │  ├─ 是 → 聚合根：独立 DbSet + 仓储
   │     │  └─ 否 → 聚合内实体：HasOne/HasMany 普通实体
   │     └─ 它是另一个聚合吗？
   │        ├─ 只需要关联 → 只存对方 Id，不配导航
   │        └─ 需要历史值 → 保存快照（OwnsOne/OwnsMany/UseJson）
   └─ 是否需要软删除、审计、乐观锁、独立查询？
      └─ 是 → 优先普通实体，不要 Owns
```

再补三条硬规则：

1. **需要软删除、审计、乐观锁、独立查询的子对象，优先普通实体，不要 `Owns`。**
2. **其它聚合默认只存 Id，不配置 `HasOne`/`HasMany` 导航。**
3. **历史事实用快照并持久化；当前事实用 Id，查询时取最新值。**

---

## 3. EF 映射手段对照

| 配置 | 适用对象 | 是否独立表 | 是否有独立 Id | 是否自动加载 | 能否独立 `DbSet` |
|---|---|---|---|---|---|
| `OwnsOne` | 单值对象/快照 | 默认同表 | 无 | 是 | 否 |
| `OwnsMany` | 值对象/快照集合 | 默认独立表 | 无（所有权复合键） | 是 | 否 |
| `HasOne` | 聚合内实体 | 独立表 | 有 | 否，需聚合加载 | 是 |
| `HasMany` | 聚合内实体集合 | 独立表 | 有 | 否，需聚合加载 | 是 |
| `UseJson` | 值对象/集合/快照 | 同表 JSON 列 | 无 | 是 | 否 |
| `IExternalEntity` | 外部只读实体 | 外部表 | 有 | 否，独立查询 | 可查询，但不迁移 |

> 这里没有“其它聚合 + `HasOne` 导航”这一行。按本文约定，不应该这样建模。

### 3.1 `OwnsOne`：单个值对象或快照

适用：对象没有独立 Id，离开宿主没有意义，通常和宿主同表。

```csharp
public record Address : ValueObject
{
    public string Street { get; init; }
    public string City { get; init; }
    public string Country { get; init; }
}
```

```csharp
builder.OwnsOne(o => o.Address, address =>
{
    address.Property(x => x.Street).HasMaxLength(200).IsRequired();
    address.Property(x => x.City).HasMaxLength(200).IsRequired();
    address.Property(x => x.Country).HasMaxLength(50).IsRequired();
});
```

特点：

- 随宿主自动加载，不需要 `Include`；
- 不能单独 `DbSet`；
- 没有独立仓储；
- `IgnoreAutoIncludes()` 不会移除 owned 导航。

### 3.2 `OwnsMany`：值对象或快照集合

适用：集合元素没有独立身份，不需要单独查询、审计、软删除。

```csharp
public record OrderLineSnapshot(string Sku, int Quantity, decimal UnitPrice) : ValueObject;
```

```csharp
builder.OwnsMany(o => o.Lines, lines =>
{
    lines.ToTable("order_lines");
    lines.Property(x => x.Sku).HasMaxLength(50).IsRequired();
    lines.Property(x => x.Quantity).IsRequired();
    lines.Property(x => x.UnitPrice).HasPrecision(18, 2);
});
```

特点：

- 默认映射到独立表；
- 没有独立 `DbSet`，只能通过宿主查询；
- 没有独立仓储；
- 子对象不应该有软删除、审计、乐观锁等独立实体能力；
- 如果子对象有 Id、需要被其它表引用、需要单独查询，改用普通实体。

### 3.3 `HasOne` / `HasMany`：聚合内实体

适用：子对象有独立 Id，但仍然只通过聚合根访问。

```csharp
public class OrderItem : DeletionEntity<string>
{
    // Id 继承自 DeletionEntity<string>
    public string OrderId { get; }
    public Order Order { get; }
    public Product Product { get; }
    public int Units { get; }
}
```

```csharp
builder.HasMany(o => o.Items)
    .WithOne(i => i.Order)
    .HasForeignKey(i => i.OrderId)
    .OnSoftDelete();
```

特点：

- 子实体在数据库中有自己的表/行；
- 可以有 Id、审计字段、软删除、并发令牌；
- 不暴露独立仓储，外部只能通过 `Order` 访问；
- 加载 `Order` 时需要聚合加载；
- 保存时和 `Order` 共用同一个 `SaveChanges` 事务。

### 3.4 `UseJson`：值对象或快照集合

适用：只需要整体读写，不需要按元素做关系查询。

```csharp
builder.Property(o => o.Tags)
    .UseJson(typeof(HashSet<string>), JsonDataType.JSON);
```

适合：

- `List<string>`、`Dictionary<string, string>`；
- 订单快照、扩展信息；
- 不需要按元素 join、索引、独立更新的值对象集合。

不适合：

- 需要按元素查询、更新、关联的实体；
- 有独立生命周期、需要审计/软删除的对象。

### 3.5 `IExternalEntity`：外部只读表

适用：表由其它服务/系统创建和管理，本服务只读。

```csharp
public class UserInfo(string id) : ExternalEntity<string>(id)
{
    public string Name { get; set; }
}
```

特点：

- 不参与本服务的迁移；
- 不应该通过当前聚合保存；
- 框架的 `ExternalEntityAuditingStrategy` 在保存前会把它的状态强制设为 `Unchanged`，降低误改风险；
- `SaveChangesWithoutPipelineAsync` 会绕过保存管道，不享受这层保护；
- 只作为独立查询/读模型的数据源，不作为聚合导航。

### 3.6 跨聚合引用：只存 Id，不配导航

推荐：

```csharp
public class Order : DeletionAggregateRoot<string>
{
    public string BuyerId { get; private set; }
}
```

```csharp
builder.Property(o => o.BuyerId).HasMaxLength(36).IsRequired();
```

不要这样：

```csharp
// 不推荐：把另一个聚合作为 Order 的可变导航
builder.HasOne(o => o.Buyer)
    .WithMany()
    .HasForeignKey(o => o.BuyerId)
    .OnDelete(DeleteBehavior.NoAction);
```

`NoAction` 只影响删除，不会阻止：

```csharp
order.Buyer.Name = "新名字";
await unitOfWork.SaveChangesAsync();
```

如果 `Buyer` 被跟踪并标记为 `Modified`，它仍然会被更新。`HasOne`/`NoAction` 不能替代聚合边界。

### 3.7 快照：`OwnsOne`

如果订单需要保存“下单时的买家名称”，它不是其它聚合的引用，而是 Order 聚合内的值对象：

```csharp
public record BuyerSnapshot : ValueObject
{
    public string Id { get; init; }
    public string Name { get; init; }
}
```

```csharp
public class Order : DeletionAggregateRoot<string>
{
    public BuyerSnapshot Buyer { get; private set; }
}
```

```csharp
builder.OwnsOne(o => o.Buyer, buyer =>
{
    buyer.Property(x => x.Id).HasMaxLength(36).IsRequired();
    buyer.Property(x => x.Name).HasMaxLength(255);
});
```

这是持久化快照，查询时随 Order 自动加载，不需要 Join，也不会随 `UserInfo` 改名而变化。

---

## 4. 场景矩阵

| 场景 | 领域语义 | 持久化 | EF 配置 | 查询方式 |
|---|---|---|---|---|
| `Order.Address` | 值对象 | 随 Order | `OwnsOne` | 随 Order 自动加载 |
| `OrderItem.Product` | 值对象快照 | 随 OrderItem | `OwnsOne` 或 `UseJson` | 随实体加载 |
| `Order.Tags` | 值对象集合 | JSON 列 | `UseJson` | 随 Order 加载 |
| `Order.Items` → `OrderItem` | 聚合内实体，有 Id/软删除 | 独立表 | `HasMany` + `OnSoftDelete` | 聚合加载 |
| `Order.BuyerId` | 其它聚合引用 | 只存 Id | 标量属性 | 单独查询/读模型 DTO |
| `Order.Buyer` → `BuyerSnapshot` | 历史快照 | 随 Order | `OwnsOne` | 直接读快照 |
| `Order.Operators` → `OrderOperator` | 聚合内关联实体 | 关联表 | `HasMany` | 聚合加载或独立查询 |
| `Order.OperatorIds` | 多个其它聚合引用 | JSON/关联表 | `UseJson` 或关联实体 | 读模型 DTO |
| `Order.OperatorSnapshots` | 历史快照集合 | 随 Order | `OwnsMany`/`UseJson` | 直接读快照 |
| `UserInfo` | 外部只读实体 | 外部表 | `IExternalEntity` | 独立查询 |

---

## 5. `Order` 的两种推荐模型

`Order` 只能选一种 Buyer 语义，或者两者并存但职责明确。

### 5.1 方案 A：只存 `BuyerId`（当前值）

领域模型：

```csharp
public class Order : DeletionAggregateRoot<string>
{
    public string BuyerId { get; private set; }
}
```

```csharp
builder.Property(o => o.BuyerId).HasMaxLength(36).IsRequired();
```

查询当前买家：

```csharp
var dto = await context.Orders
    .AsNoTracking()
    .Where(o => o.Id == id)
    .Join(
        context.Set<UserInfo>(),
        o => o.BuyerId,
        u => u.Id,
        (o, u) => new OrderDetailsDto(o.Id, o.BuyerId, u.Name))
    .FirstOrDefaultAsync();
```

如果 `Order` 和 `UserInfo` 不在同一个数据库/上下文，分两次批量查询：

```csharp
var orders = await orderQuery.ListAsync(...);
var buyerIds = orders.Select(o => o.BuyerId).Distinct().ToArray();
var buyers = await buyerQuery.GetByIdsAsync(buyerIds);
var map = buyers.ToDictionary(b => b.Id);
```

适用：

- 买家信息是“当前值”，改名后希望显示新名字；
- 不需要保存下单时的名称；
- 读模型可以用 DTO/投影，不需要 `Order.Buyer` 属性。

### 5.2 方案 B：保存 `BuyerSnapshot`（历史值）

领域模型：

```csharp
public record BuyerSnapshot : ValueObject
{
    public string Id { get; init; }
    public string Name { get; init; }
}

public class Order : DeletionAggregateRoot<string>
{
    public BuyerSnapshot Buyer { get; private set; }
}
```

```csharp
builder.OwnsOne(o => o.Buyer, buyer =>
{
    buyer.Property(x => x.Id).HasMaxLength(36).IsRequired();
    buyer.Property(x => x.Name).HasMaxLength(255);
});
```

创建订单时写入快照：

```csharp
var order = Order.Create(
    BuyerSnapshot.Create(session.UserId, session.UserDisplayName),
    address,
    description);
```

查询时直接读：

```csharp
var dto = new OrderDetailsDto(order.Id, order.Buyer.Id, order.Buyer.Name);
```

适用：

- 订单需要展示下单时的买家名称；
- 买家后来改名，不应改变历史订单；
- 快照和订单同事务保存，不需要 Join。

### 5.3 如何选择

| 问题 | 选 `BuyerId` | 选 `BuyerSnapshot` |
|---|---|---|
| 买家改名后，历史订单显示新名字还是旧名字 | 新名字 | 旧名字 |
| 是否需要保存下单时的名称 | 否 | 是 |
| 是否愿意为快照增加列 | 否 | 是 |
| 查询是否需要 Join 当前买家 | 是 | 否 |

不要同时把 `BuyerId` 和 `BuyerSnapshot.Id` 当作两个可独立变化的事实；如果两者并存，必须明确一个是引用、一个是历史快照，并在创建后不再修改快照。

### 5.4 当前 Sample 的调整

当前 Sample 已按方案 B 调整：

- `Order.Buyer` 从 `UserInfo` 导航改为 `BuyerSnapshot`；
- `OrderConfiguration` 使用 `OwnsOne(o => o.Buyer, ...)`，不再配置 `HasOne(x => x.Buyer)`；
- `OrderingQuery` 不再 `Include(x => x.Buyer)`，快照随 Order 自动加载；
- `OrderDto.Buyer` 改为 `BuyerSnapshot`；
- 创建订单时由 `BuyerSnapshot.Create(session.UserId, session.UserDisplayName)` 写入快照。

这样 `UserInfo` 仍然是外部只读实体，但不再作为 `Order` 的导航，避免误 `Include` 和误改跨聚合实体。

---

## 6. 多个引用：`List<Operator>`

### 6.1 方案 A：关联表只存 Id

`OrderOperator` 是 Order 聚合内的关联实体，不是值对象：

```csharp
public class OrderOperator : EntityBase<long>
{
    public string OrderId { get; private set; }
    public string OperatorId { get; private set; }
    public string Role { get; private set; }
    public DateTimeOffset AssignedAt { get; private set; }
}
```

```csharp
builder.HasMany(o => o.Operators)
    .WithOne()
    .HasForeignKey(x => x.OrderId)
    .OnDelete(DeleteBehavior.ClientCascade);
```

特点：

- 只存对方的 `OperatorId`；
- 可以按 `OperatorId` 反查订单；
- 可以有角色、时间等附加字段；
- 属于 Order 聚合，不暴露独立仓储。

> 框架约定不生成数据库外键，删除 Order 时如果关联实体未加载，可能留下悬挂行。应在聚合中显式维护关联集合，或按团队约定清理。

### 6.2 方案 A 变体：只有 Id 集合

如果不需要角色、时间，也不需要按 OperatorId 反查：

```csharp
public IReadOnlyCollection<string> OperatorIds { get; private set; }
```

```csharp
builder.Property(o => o.OperatorIds)
    .UseJson(typeof(HashSet<string>), JsonDataType.JSON);
```

适合简单标签集合；需要关系查询时改用关联表。

### 6.3 方案 B：历史快照集合

如果保存的是“下单时操作人的姓名/角色”，它不再是引用，而是值对象集合：

```csharp
public record OperatorSnapshot(string OperatorId, string Name, string Role) : ValueObject;
```

```csharp
builder.OwnsMany(o => o.Operators, operators =>
{
    operators.ToTable("order_operator_snapshots");
    operators.Property(x => x.OperatorId).HasMaxLength(36).IsRequired();
    operators.Property(x => x.Name).HasMaxLength(200).IsRequired();
    operators.Property(x => x.Role).HasMaxLength(50);
});
```

---

## 7. 快照 vs 引用

| 问题 | 快照 | 引用 |
|---|---|---|
| 数据变化后历史记录是否跟着变 | 否 | 是 |
| 存什么 | Id + 当时的展示字段 | 只存对方 Id |
| EF 映射 | `OwnsOne`、`OwnsMany`、`UseJson` | 标量 Id；不配导航 |
| 查询 | 直接读快照 | 读模型 DTO/投影或单独查询 |
| 适合 | 历史订单、发票、审计展示 | 当前业务决策、关联、权限判断 |
| 是否属于当前聚合 | 是 | 否 |

规则：

1. **快照是不可变的历史事实**，创建后不随对方变化；需要修正时走明确的数据修正流程。
2. **引用只存 Id**，需要最新数据时查询对方。
3. **不要把快照用于当前授权、风控、身份判断**；这些场景使用 Id 查询当前数据。
4. **一个字段只承担一种语义**：要么是当前的引用，要么是历史快照，不要混用。

---

## 8. 查询模式

### 8.1 读模型：投影到 DTO

推荐直接投影，不返回带临时买家属性的领域实体：

```csharp
var dto = await context.Orders
    .AsNoTracking()
    .Where(o => o.Id == id)
    .Select(o => new OrderDetailsDto(
        o.Id,
        o.BuyerId,
        context.Set<UserInfo>()
            .Where(u => u.Id == o.BuyerId)
            .Select(u => u.Name)
            .FirstOrDefault()))
    .FirstOrDefaultAsync();
```

一次查询，不跟踪 `Order`，不需要把买家信息塞回领域实体。

### 8.2 同库有导航时：投影而不是 Include

如果读模型确实配置了导航，投影仍然不会物化/跟踪被投影的实体：

```csharp
var dto = await context.Orders
    .AsNoTracking()
    .Where(o => o.Id == id)
    .Select(o => new OrderDetailsDto(o.Id, o.BuyerId, o.Buyer.Name))
    .FirstAsync();
```

但写模型不建议配置跨聚合导航；这仅用于读模型。

### 8.3 跨库/跨 DbContext：批量查询后在内存拼装

EF 不能跨两个 DbContext/数据库做 JOIN：

```csharp
var orders = await orderQuery.ListAsync(...);
var buyerIds = orders.Select(o => o.BuyerId).Distinct().ToArray();
var buyers = await buyerQuery.GetByIdsAsync(buyerIds);
var buyerMap = buyers.ToDictionary(b => b.Id);

var dtos = orders.Select(o => new OrderDetailsDto(
    o.Id,
    o.BuyerId,
    buyerMap[o.BuyerId].Name)).ToList();
```

### 8.4 避免 N+1

不要：

```csharp
foreach (var order in orders)
{
    var buyer = await buyerQuery.GetByIdAsync(order.BuyerId); // 循环单查
}
```

要：

```csharp
var buyerIds = orders.Select(o => o.BuyerId).Distinct().ToArray();
var buyers = await buyerQuery.GetByIdsAsync(buyerIds); // 批量 IN
```

### 8.5 读查询不跟踪

```csharp
var orders = await context.Orders
    .AsNoTracking()
    .Where(...)
    .ToListAsync();
```

如果整个读侧都只读，使用独立的查询 DbContext，并把默认跟踪行为设为 `NoTracking`：

```csharp
optionsBuilder.UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking);
```

### 8.6 不要把 `Find` 当作完整聚合入口

`DbSet.Find` 在实体已被跟踪时直接从 ChangeTracker 返回，不会重新查询导航。需要完整聚合时，使用仓储的 `Find`/`FirstOrDefault` 查询路径，或显式加载聚合成员。

---

## 9. 完整聚合加载

### 9.1 owned 类型

`OwnsOne`/`OwnsMany` 由 EF 自动加载，不需要 `Include`，也不需要聚合加载约定。

### 9.2 聚合内实体

`EfRepository` 按 EF 模型和聚合根缓存加载计划。默认 `Store` 从主端沿一对一、一对多导航递归生成 `Include`，例如 `Order.Items.Discounts`。同一类型在不同分支分别加载；遇到当前路径中已出现的类型就停止该分支。Owned 由 EF 自动加载，计划仍会遍历其下的普通实体。

计划跳过从端到主端的反向导航、多对多跳过导航、其他聚合根及 `IExternalEntity`。普通实体若不属于聚合，可显式排除整个分支：

```csharp
builder.Navigation(x => x.History).ExcludeFromAggregate();
```

排除只影响仓储生成的路径和删除前检查，不会禁用模型级 `AutoInclude`、EF 跟踪修复或级联删除。跨聚合仍建议只保存 Id。直接查询 `DbContext` 不会套用仓储计划。仓储默认使用 `SplitQuery`，可设置 `UseQuerySplittingBehavior = false` 改为单查询。

### 9.3 删除与启动检查

按主键删除通过 `Find` / `FindAsync` 加载当前查询过滤器可见的聚合，再触发 EF 客户端级联。软删除关系逐层配置 `OnSoftDelete()`（必需外键 + `ClientCascade`），从实体实现 `IDeletion`，使删除审计保留各级外键。仅设置根的 `IsDeleted` 不会触发级联。

直接传入实体时，仓储检查已有聚合的跟踪状态和每级导航的 `IsLoaded`，缺失时抛出 `InvalidOperationException` 并指出路径。EF 会把过滤式 `Include` 的集合也标记为已加载，因此删除前应通过仓储加载完整聚合，避免传入手工裁剪的集合。

`UseMicroserviceFramework()` 启动时检查注册的上下文。循环、跨聚合或外部实体导航、可空外键、缺少级联、混用软硬删除会产生告警。配置了 `OnSoftDelete()` 但从实体未实现 `IDeletion` 会导致启动失败。

`AggregateLoadOptions` 默认在深度超过 3（根为 0）、节点超过 10（含根）、集合超过 5 或同一父节点的集合超过 3 时告警。统计包含 Owned，按路径计数；阈值不会截断查询。

`SplitQuery` 是性能工具，不是边界工具；聚合过大时应拆分聚合，而不是依赖查询拆分掩盖模型问题。

---

## 10. 跨聚合写安全

### 10.1 只存 Id 就没有跨聚合写入

```csharp
public string BuyerId { get; private set; }
```

`Order` 没有 `Buyer` 导航，就不可能通过 `Order` 修改 `UserInfo`；这是最简单、最可靠的边界。

### 10.2 不要依赖 `NoAction` 防修改

```csharp
.OnDelete(DeleteBehavior.NoAction)
```

它只阻止数据库级联删除，不会阻止：

```csharp
order.Buyer.Name = "新名字";
await unitOfWork.SaveChangesAsync();
```

### 10.3 外部只读实体的兜底

如果模型中仍有 `IExternalEntity` 导航，框架的 `ExternalEntityAuditingStrategy` 会在保存前把它的状态强制设为 `Unchanged`，降低误改风险。但这只是兜底，不是聚合边界；写模型仍应只存 Id。

### 10.4 一个聚合一个事务

多 DbContext 场景下，主上下文始终写入；其他上下文默认只读，只有显式设置
`DbContextSettings.IsWritable=true` 才会被工作单元保存。多个可写上下文各自使用独立事务，
不能保证跨库原子性。

聚合之间的一致性优先使用领域事件、集成事件、Outbox 或 Saga。不要把多个聚合的写入塞进一个 `SaveChanges` 来“保证原子性”：

- 同库同事务可以做到，但会扩大事务边界、增加锁冲突；
- 不同库/不同 DbContext 无法靠单个 `SaveChanges` 保证原子性；
- 跨聚合修改会让聚合边界失效。

---

## 11. 常见误区

| 误区 | 问题 | 正确做法 |
|---|---|---|
| 属于聚合就用 `OwnsMany` | 丢失 Id、独立查询、软删除、审计能力 | 有独立身份用普通实体 + `HasMany` |
| `OwnsMany` 存有 Id 的子实体 | 子实体没有真正独立身份 | 用普通实体 |
| 其它聚合配 `HasOne` 导航 | 误 `Include`、误改、跨库不可用 | 只存 Id，不配导航 |
| `HasOne + NoAction` 就以为安全 | 只防删除，不防修改 | 只存 Id |
| 当前引用用 `OwnsOne` 持久化 | 保存了过期数据，历史/当前混在一起 | 只存 Id，查询最新 |
| 历史快照用引用 | 对方改名后历史订单显示变化 | 持久化快照 |
| 用 `Include` 加载其它聚合 | 跟踪、误改、耦合、跨库不可用 | 读模型 DTO/投影或单独查询 |
| 读接口返回领域实体 | 读模型与写模型混用 | 返回 DTO |
| 多个集合导航单查询 | 笛卡尔积 | `SplitQuery` 或拆分查询 |

---

## 12. 落地检查清单

- [ ] 这个对象有独立身份吗？没有 → 值对象。
- [ ] 这个对象需要独立仓储/事务吗？需要 → 聚合根。
- [ ] 这个对象只是随聚合根存在吗？是 → 聚合内实体，普通 `HasOne`/`HasMany`。
- [ ] 这个对象有软删除、审计、乐观锁吗？有 → 不要 `Owns`。
- [ ] 这个对象是其它聚合的引用吗？是 → 只存 Id，不配导航。
- [ ] 这个对象是历史快照吗？是 → 持久化值对象/JSON，不要 Join 最新值。
- [ ] 这个对象是外部只读表吗？是 → `IExternalEntity`，独立查询。
- [ ] 读接口是否使用 DTO/投影，而不是返回领域实体？
- [ ] 读查询是否 `AsNoTracking`/投影，避免意外跟踪？
- [ ] 批量查询是否使用 `IN`，避免循环单查？
- [ ] 多个集合导航是否使用 `SplitQuery`，避免笛卡尔积？
- [ ] 跨聚合写入是否使用事件/Outbox/Saga，而不是一个大事务？

---

## 13. 相关代码

- 聚合根与实体基类：`src/MSFramework/Domain/`
- 值对象基类：`src/MSFramework/Domain/ValueObject.cs`
- 外部实体：`src/MSFramework/Domain/ExternalEntity.cs`
- EF 实体配置基类：`src/MSFramework.Ef/EntityTypeConfigurationBase.cs`
- 软删除关系配置：`src/MSFramework.Ef/Extensions/ReferenceCollectionBuilderExtensions.cs`
- JSON 列配置：`src/MSFramework.Ef/Extensions/JsonPropertyBuilderExtensions.cs`
- 审计策略（含外部实体只读保护）：`src/MSFramework.Ef/Auditing/EntityAuditingStrategies.cs`
- 示例订单模型：`src/Sample/Ordering.Domain/AggregateRoots/Order/`
- 示例订单配置：`src/Sample/Ordering.Infrastructure/EntityConfigurations/OrderConfiguration.cs`
