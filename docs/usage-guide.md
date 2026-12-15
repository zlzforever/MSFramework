# MSFramework 使用说明书（面向 AI 智能体）

> **用途**：供 AI 编程助手/智能体导入后生成正确的业务代码。
> **权威性**：内容以仓库源码为准（版本 0.15.x，.NET 10）。与记忆中的其它框架（ABP 等）混淆前，先对照本文。
> **配套文档**：`docs/domain-modeling-and-ef-mapping.md`（建模规范）、`template/Content/README.md`（模板工程）、`src/MSFramework/LocalEvent/readme.md`（本地事件语义）。

## 目录

1. [全局约定](#1-全局约定必读)
2. [分层结构](#2-分层结构)
3. [领域模型](#3-领域模型)
4. [仓储与源生成器](#4-仓储与源生成器)
5. [应用层](#5-应用层)
6. [EF Core 基础设施](#6-ef-core-基础设施)
7. [ASP.NET Core 层](#7-aspnet-core-层)
8. [本地事件](#8-本地事件)
9. [配置参考](#9-配置参考)
10. [智能体常见错误清单](#10-智能体常见错误清单)
11. [交付前检查清单](#11-交付前检查清单)

---

## 1. 全局约定（必读）

| 约定 | 内容 |
|---|---|
| 命名空间 | 一律 `MicroserviceFramework.*`，**不是** `MSFramework.*`（包名才是 `MSFramework.*`） |
| 目标框架 | .NET 10（`net10.0`），C# `latest` |
| 主键白名单 | `string` / `int` / `long` / `ObjectId`（MongoDB.Bson）/ `Guid`；复合主键用无键仓储 `IRepository<T>` |
| 框架初始化 | `AddMicroserviceFramework` **整个进程只能调用一次**；多个程序集要在首次调用的 `scanAssemblyPrefixes` 里全部传入 |
| 事务提交 | 写请求由工作单元过滤器统一提交，处理器/控制器**不要**手动嵌套 `SaveChanges` |
| 时间 | 框架审计统一使用本地时间 `DateTimeOffset.Now` |
| 数据库外键 | **框架不生成数据库外键**，引用完整性由领域逻辑负责 |
| 类型自动注册 | 实现了 `ISingletonDependency` / `IScopeDependency` / `ITransientDependency` 的类型按程序集前缀扫描自动注册 |

---

## 2. 分层结构

```
src/
  MyApi.Domain/            # 聚合根、值对象、领域事件、仓储接口（partial，源生成器补齐）
  MyApi.Application/       # Request/Handler、查询、DTO、集成事件、AutoMapper Profile
  MyApi.Infrastructure/    # DbContext、EF 映射、仓储实现（partial，源生成器补齐）
  MyApi.API/               # 组合根、控制器
```

依赖方向：`API → Application / Infrastructure`，`Infrastructure → Application → Domain`。
Domain 不引用技术适配包（仅依赖核心包 `MSFramework`，其中包含 MongoDB.Bson）。

---

## 3. 领域模型

### 3.1 基类选择

| 需求 | 基类 | 自动提供的属性 |
|---|---|---|
| 纯实体 | `EntityBase<TKey>` | `Id`、领域事件集合 |
| 记录创建 | `CreationEntity<TKey>` / `CreationAggregateRoot<TKey>` | `CreationTime`、`CreatorId`、`CreatorName` |
| 记录修改 | `ModificationEntity<TKey>` / | 上述 + `LastModifierId`、`LastModifierName`、`LastModificationTime` |
| 软删除 | `DeletionEntity<TKey>` / `DeletionAggregateRoot<TKey>` | 上述 + `IsDeleted`、`DeleterId`、`DeleterName`、`DeletionTime` |

- 键约定为 `ObjectId` 时可直接用无泛型快捷基类：`CreationAggregateRoot(ObjectId id)` 等。
- 创建/删除赋值只允许一次：`SetCreation` / `SetDeletion` 已有值时不再覆盖（由框架在保存时统一调用，业务代码不要自己调）。
- 乐观锁：实现 `IOptimisticLock`，框架维护 `string ConcurrencyStamp`。

```csharp
public class Product : CreationAggregateRoot<string>, IOptimisticLock
{
    private Product(string id) : base(id) { }

    public string Name { get; private set; }
    public int Price { get; private set; }

    public static Product Create(string name, int price)
    {
        var product = new Product(ObjectId.GenerateNewId().ToString()) { Name = name, Price = price };
        product.AddDomainEvent(new ProductCreatedEvent { Id = product.Id, Name = name });
        return product;
    }
}
```

### 3.2 枚举（Enumeration）

智能枚举不是 C# enum，而是类：构造 `(string id, string name)`，成员为 `public static readonly` 字段，通过反射发现并缓存。框架自动提供属性转换器与模型绑定器（`EnumerationModelBinderProvider`），**JSON/数据库存 `Id` 字符串**。

### 3.3 领域事件

- 事件类型：`abstract record XxxEvent : DomainEvent`（`DomainEvent : Request`）。
- 聚合内 `AddDomainEvent(event)` 收集；EF 保存时在**与业务同一个事务**内派发。
- 处理器：实现 `IDomainEventHandler<TEvent>`（即 `IRequestHandler<TEvent>`），签名 `Task HandleAsync(TEvent e, CancellationToken ct)`。
- 需要跨进程/高可靠 → 用消息队列（CAP Outbox / Dapr Pub/Sub），不要用领域事件或本地事件硬扛。

### 3.4 外部实体

外部只读数据用 `ExternalEntity<TKey>` + `IExternalEntityRepository<TEntity, TKey>`（`Load(key, factory)` 惰性占位，不迁移表）。

---

## 4. 仓储与源生成器

**这是本框架最容易踩的隐式约定**：仓储接口和实现由 `MSFramework.Ef.Analyzers` 的 `RepositoryGenerator` 增量生成。

生成规则：
1. 聚合根的命名空间必须包含 `AggregateRoots` 或 `Aggregates` 段，否则**不生成**仓储并报诊断 `MSF0002`（warning）；
2. 聚合根在全局命名空间 → 报错 `MSF0001`（error）；
3. 生成产物（以聚合根 `Ordering.Domain.AggregateRoots.Product` 为例）：
   - 接口 `Ordering.Domain.Repositories.IProductRepository`（`partial interface`，领域层）
   - 实现 `Ordering.Infrastructure.Repositories.ProductRepository : EfRepository<Product, string>, IProductRepository`（`partial class`，构造函数注入 `DbContextFactory`）
   - 命名空间按 `Domain → Infrastructure`、`AggregateRoots → Repositories` 推导。

业务代码这样用：

```csharp
// 领域层：只写 partial 接口，扩展自己的方法
namespace Ordering.Domain.Repositories;

public partial interface IOrderRepository
{
    Task<Order> FindByNumberAsync(string number, CancellationToken ct = default);
}

// 基础设施层：partial class 补实现；可开启查询拆分
public partial class OrderRepository
{
    public OrderRepository(DbContextFactory dbContextFactory) : base(dbContextFactory)
    {
        UseQuerySplittingBehavior = true;
    }
}
```

`EfRepository` / `IRepository<TAggregateRoot, TKey>` 核心方法：
`Find(id)` / `FindAsync(id)`、`FindAsync(predicate)`（无键版本）、`Add/AddAsync`、`Delete/DeleteAsync(id 或实体)`。注入开放泛型 `IRepository<Product, string>` 也可用（自动解析为 `EfRepository`）。

多上下文取上下文：`IDbContextFactory.GetDbContext<TEntity>()` 返回承载 `TEntity` 映射的上下文（查询其它聚合目录等场景）。

---

## 5. 应用层

### 5.1 请求/处理器（Mediator 模式）

```csharp
// 命令：record，继承 Request（无返回值）或 Request<TResponse>
public record CreateProductCommand(string Name, int Price) : Request<string>;

// 处理器：自动按程序集前缀扫描注册（Scoped）
public class CreateProductCommandHandler(IRepository<Product, string> repo)
    : IRequestHandler<CreateProductCommand, string>
{
    public async Task<string> HandleAsync(CreateProductCommand request, CancellationToken ct)
    {
        var product = Product.Create(request.Name, request.Price);
        await repo.AddAsync(product, ct);
        return product.Id;   // 提交由外层工作单元完成，这里不 SaveChanges
    }
}

// 控制器中派发
await mediator.SendAsync(command, cancellationToken);          // 无返回值
var id = await mediator.SendAsync<string>(command, ct);        // 有返回值
```

### 5.2 会话（ISession）

`ISession`（`MicroserviceFramework.Application`）：`UserId`、`UserName`、`UserDisplayName`、`Email`、`PhoneNumber`、`Roles`、`Subjects`、`TraceIdentifier`、`GetValue(SessionField)`。
在 ASP.NET Core 中由 `HttpSession` 从当前请求的 JWT claims 构建（`ClaimTypes.*` 与 `JwtClaimTypes.*`），控制器基类上直接用 `Session` 属性。额外请求字段：`z-orientation`、`z-device-id` 头。

### 5.3 对象映射

实现 `IObjectAssembler.To<TDest>(source)`；AutoMapper 的 `Profile` 子类按前缀扫描自动注册。

### 5.4 分页

```csharp
// IQueryable 扩展（MicroserviceFramework.Linq.Expression）
var result = await query.PagedQueryAsync(page, limit, ct);
// PaginationResult<T>(Page, Limit, Total, Data)
// 规则：page < 1 → 1；limit < 1 → 10；limit 上限 Defaults.MaxLimit = 500
```

---

## 6. EF Core 基础设施

### 6.1 DbContext

```csharp
public class OrderingContext(DbContextOptions<OrderingContext> options)
    : DbContextBase(options)
{
    protected override void ApplyConfiguration(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyAuditingConfiguration(); // 审计实体映射（可选）
    }
}
```

实体映射配置继承 `EntityTypeConfigurationBase<TEntity, TDbContext>` 并实现 `Configure(EntityTypeBuilder<T>)`，由配置查找器自动发现，无需手动 `ApplyConfiguration` 每个类。

### 6.2 注册与 Provider

```csharp
services.AddDbContextPool<OrderingContext>(configuration, (settings, provider, x) =>
{
    if (string.IsNullOrWhiteSpace(settings.ConnectionString))
        throw new InvalidOperationException("连接串未配置");

    // 按 settings.DatabaseType 分发；MySQL 不要在启动期 AutoDetect 生产库时可改显式 ServerVersion
    x.UseMySql(ServerVersion.AutoDetect(settings.ConnectionString), y => y.Load(settings));
    // PostgreSQL: x.UseNpgsql(y => y.Load(settings));
    // SQL Server: x.UseSqlServer(y => y.Load(settings));
});
```

`AddDbContextPool<TContext>(IConfiguration, ...)` 自动从配置节 `DbContexts` 中按 `DbContextTypeName` 匹配该上下文的设置。

### 6.3 内置约定（不要手动重复实现）

- **软删除查询过滤器**自动附加（`IDeletion` 实体查询自动排除已删除）；聚合集合移除子项会转换为软删除。
- **JSON 列**：`builder.Property(x => x.Extra).UseJson()`（PostgreSQL 默认 JSONB），值比较器为深比较。
- **枚举转换**、`ObjectId` 转换自动注册。
- 字符串长度约定 255（不是 256）；Owned 类型纳入模型构建。
- **不生成数据库外键**。

### 6.4 迁移与初始化

```bash
dotnet ef migrations add Init -s src/MyApi.API -p src/MyApi.Infrastructure -c MyDbContext
dotnet ef database update -s src/MyApi.API -p src/MyApi.Infrastructure
```

- `AutoMigrationEnabled` 默认关闭：生产由部署任务执行迁移，开发可打开。
- 启动初始化器：继承 `InitializerBase`（或 EF 的 `EntityFrameworkInitializerBase`），在 `app.UseMicroserviceFramework()` 时按 `Order` **降序**执行（值越大越先执行）。

---

## 7. ASP.NET Core 层

### 7.1 组合根（完整顺序示例）

```csharp
services.AddControllers(x =>
{
    x.Filters.AddUnitOfWork();          // 工作单元提交
    x.Filters.AddAudit();               // 审计记录
    x.Filters.AddGlobalException();     // 全局异常 → ApiResult
    x.Filters.AddResponseWrapper();     // 响应包装
    x.ModelBinderProviders.Insert(0, new ObjectIdModelBinderProvider());
    x.ModelBinderProviders.Insert(0, new EnumerationModelBinderProvider());
})
.ConfigureInvalidModelStateResponse();

services.AddMicroserviceFramework(builder =>
{
    builder.UseAspNetCoreExtension();         // Web 扩展（Session 等）
    builder.UseScopeServiceProvider();        // 请求级 Scope
    builder.UseOptionsType(configuration);    // Options 类型约定绑定
    builder.UseDependencyInjectionLoader();   // 程序集扫描注册
    builder.UseAutoMapperObjectAssembler();   // IObjectAssembler
    builder.UseLocalEventPublisher();         // 本地事件
    builder.UseEntityFramework();             // 仓储、工作单元
    builder.UseEfAuditing<OrderingContext>(); // 审计与业务同事务
}, "MyApi");                                   // ← 程序集扫描前缀，必须覆盖所有业务程序集

// 启动管道最后
app.UseMicroserviceFramework();               // 运行初始化器
```

### 7.2 控制器基类

继承 `ApiControllerBase`，提供 `Session`（当前用户会话）与 `Logger` 属性。

### 7.3 工作单元过滤器的精确行为（高频错误点）

- 仅对 **POST / PUT / PATCH / DELETE** 提交；**GET 请求中的变更追踪改动会被静默丢弃**（不要在查询接口里改实体）。
- 以下情况不提交：action 抛异常、请求取消、响应状态码 ≥ 400、结果为失败包装、标了 `[NoUnitOfWork]`。
- 单个工作单元只提交主上下文；多上下文场景自行控制。

### 7.4 统一响应（ApiResult）

```json
{ "success": true, "code": 0, "msg": "", "data": { } }
```

- action 返回值自动包装；HTTP 204、已是 `ApiResult`、带 `Internal-Call` 头的内部调用不包装。
- `ApiResult<T>` 有从 `T` 的隐式转换，直接返回业务对象即可。

### 7.5 异常 → 响应映射

| 抛出 | 响应 |
|---|---|
| `UnauthorizedAccessException` | HTTP 403，msg = "无权访问" |
| `MicroserviceFrameworkFriendlyException(code, msg)` | HTTP 200，`code`/`msg` 透传给客户端 |
| `MicroserviceFrameworkConflictException(code, msg)` | HTTP 409，业务码透传 |
| `DbUpdateConcurrencyException` | "数据已被其他操作修改，请刷新后重试" |

业务失败优先抛 `MicroserviceFrameworkFriendlyException` / `MicroserviceFrameworkConflictException`，不要抛裸 `Exception`。

---

## 8. 本地事件

进程内、**尽力而为（best-effort）** 的旁路事件通道。

```csharp
public record ProductCreatedEvent(string Id) : EventBase;

public class SendWelcomeSmsHandler : IEventHandler<ProductCreatedEvent>
{
    public Task HandleAsync(ProductCreatedEvent @event, CancellationToken ct = default) { ... }
}

// 发布
await eventPublisher.PublishAsync(new ProductCreatedEvent(product.Id), cancellationToken);
```

**可靠性语义（必须遵守）**：
- 无重试、无死信：Handler 抛异常仅记日志，事件即丢弃；
- 停机不排空：进程停止时未消费事件丢失；
- 有界管道容量 2000，写满最多等 `PublishTimeout`（默认 30 秒）后抛 `TimeoutException`；
- Handler 在独立 Task + 独立 Scope 运行，其工作单元与发布方**不共享事务**。

**决策规则**：需要事务一致 → 用聚合领域事件；需要重试/跨服务/不丢失 → 用 MQ（CAP/Dapr）；只有"丢了也无所谓"的旁路逻辑才用本地事件。

---

## 9. 配置参考

`appsettings.json` 的 `DbContexts` 节（数组，按 `DbContextTypeName` 匹配上下文）：

```json
{
  "DbContexts": [
    {
      "DbContextTypeName": "MyApi.Infrastructure.OrderingContext, MyApi.Infrastructure",
      "DatabaseType": "mysql",
      "ConnectionString": "Server=...;Database=...;",
      "AutoMigrationEnabled": false,
      "AutoTransactionsEnabled": false,
      "UseUnderScoreCase": true,
      "MaxBatchSize": 500,
      "CommandTimeout": 30,
      "EnableSensitiveDataLogging": false
    }
  ]
}
```

生产环境通过环境变量注入：`DbContexts__0__ConnectionString` 等；敏感配置优先 User Secrets / Secret 系统，不要提交密码。

---

## 10. 智能体常见错误清单

1. **命名空间写错**：`using MSFramework.Domain;` ❌ → `using MicroserviceFramework.Domain;` ✅
2. **聚合根命名空间缺 `AggregateRoots` 段** → 仓储接口/实现不生成，编译报找不到仓储（看 MSF0001/MSF0002 诊断）。
3. **在 GET 请求里修改被追踪实体** → 不会被提交，且无任何提示。
4. **在 Handler/控制器里手动 `SaveChanges`** → 工作单元由过滤器统一提交；嵌套提交会破坏事务语义。
5. **用本地事件做关键业务**（发券、扣库存、发通知但必须送达）→ best-effort 会丢；改用领域事件（同事务）或 MQ Outbox。
6. **假设框架生成外键** → 不会；引用完整性靠领域逻辑 + 索引自行保证。
7. **把聚合根放在全局命名空间** → MSF0001 编译错误。
8. **`AddMicroserviceFramework` 调用两次或漏传扫描前缀** → 前者抛异常，后者导致 Handler/Profile 等没被注册。
9. **绕过 `DbContextFactory` 自建 DbContext** → 上下文查找、审计、软删除过滤器都会失效。
10. **枚举用 C# `enum` 而不是 `Enumeration` 类** → 与框架的转换器/绑定器约定不匹配。
11. **分页 limit 超过 500** → 被 `Defaults.MaxLimit` 静默截断。

---

## 11. 交付前检查清单

- [ ] 所有 `using` 都是 `MicroserviceFramework.*`
- [ ] 聚合根命名空间含 `AggregateRoots`（或 `Aggregates`），仓储接口/实现均为 `partial`
- [ ] 命令/事件为 `record`，处理器实现 `IRequestHandler` / `IDomainEventHandler` / `IEventHandler`，无手动 DI 注册
- [ ] 控制器继承 `ApiControllerBase`，写接口返回业务对象（自动包装 ApiResult）
- [ ] 无手动 `SaveChanges`（除非确有多上下文提交需求且有注释说明）
- [ ] 领域事件用于事务内一致性，本地事件仅用于可丢失的旁路逻辑
- [ ] 修改了实体映射后已生成 EF 迁移
- [ ] 连接串等敏感配置走 User Secrets / 环境变量，未写入代码或 appsettings 提交
