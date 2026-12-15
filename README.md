# MSFramework

[![NuGet](https://img.shields.io/nuget/v/MSFramework.svg)](https://www.nuget.org/packages/MSFramework)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
![.NET 10](https://img.shields.io/badge/.NET-10.0-purple)

MSFramework 是一个面向 .NET 10 的轻量级 DDD（领域驱动设计）框架，基于 ASP.NET Core 与 EF Core，提供聚合根、仓储、工作单元、领域事件、审计、统一响应包装等开箱即用的构建块，帮助你以领域模型为中心组织业务代码。

> 注意：包名为 `MSFramework.*`，命名空间统一为 `MicroserviceFramework.*`。

## 特性

- **DDD 构建块**：聚合根（`CreationAggregateRoot` / `DeletionAggregateRoot`）、实体、值对象、枚举类型、领域事件（`AddDomainEvent`）、软删除（`IDeletion`）、乐观锁（`IOptimisticLock`）、创建/修改审计（`ICreation` / `IModification`）
- **仓储与工作单元**：`IRepository<TAggregateRoot, TKey>` 泛型仓储（框架自动注册 EF 实现）、`IUnitOfWork`、复合主键无键仓储
- **EF Core 集成**：`DbContextBase` 基类、JSON 列映射、按约定自动配置实体、审计数据与业务变更同事务落库
- **多数据库支持**：MySQL、PostgreSQL、SQL Server
- **进程内事件**：本地事件通道（`IEventPublisher`），旁路处理不影响主业务
- **对象映射**：AutoMapper 集成（`IObjectAssembler`）
- **Web 集成**：`ApiControllerBase`、统一响应包装（`ApiResult`）、全局异常过滤、审计过滤、工作单元过滤、用户会话（`ISession`）
- **分析器**：随包分发的 Roslyn 分析器（`MSFramework.Analyzers`、`MSFramework.Ef.Analyzers`），在编译期检查框架使用约定
- **项目模板**：`dotnet new msframework-api` 一键生成完整 DDD API 工程

## NuGet 包

| 包 | 说明 |
|---|---|
| [MSFramework](https://www.nuget.org/packages/MSFramework) | 核心：领域模型、事件、会话、依赖注入扩展 |
| [MSFramework.AspNetCore](https://www.nuget.org/packages/MSFramework.AspNetCore) | ASP.NET Core 集成：响应包装、过滤器、会话 |
| [MSFramework.Ef](https://www.nuget.org/packages/MSFramework.Ef) | EF Core 集成：DbContext、仓储、工作单元、审计 |
| [MSFramework.Ef.MySql](https://www.nuget.org/packages/MSFramework.Ef.MySql) | MySQL Provider |
| [MSFramework.Ef.PostgreSql](https://www.nuget.org/packages/MSFramework.Ef.PostgreSql) | PostgreSQL Provider |
| [MSFramework.Ef.SqlServer](https://www.nuget.org/packages/MSFramework.Ef.SqlServer) | SQL Server Provider |
| [MSFramework.Ef.Design](https://www.nuget.org/packages/MSFramework.Ef.Design) | 设计时支持（迁移工具等） |
| [MSFramework.AutoMapper](https://www.nuget.org/packages/MSFramework.AutoMapper) | AutoMapper 对象映射集成 |
| [MSFramework.Serialization.Newtonsoft](https://www.nuget.org/packages/MSFramework.Serialization.Newtonsoft) | Newtonsoft.Json 序列化 |
| [MSFramework.Analyzers](https://www.nuget.org/packages/MSFramework.Analyzers) | Roslyn 分析器 |
| [MSFramework.Ef.Analyzers](https://www.nuget.org/packages/MSFramework.Ef.Analyzers) | EF 使用规约分析器 |
| [MSFramework.API.Template](https://www.nuget.org/packages/MSFramework.API.Template) | `dotnet new` 项目模板 |

## 快速开始

### 方式一：使用项目模板（推荐）

```bash
dotnet new install MSFramework.API.Template
dotnet new msframework-api -n MyCompany.MyApi
```

模板生成一个开箱即用的 .NET 10 DDD API 工程：分层（API / Application / Domain / Infrastructure）、MySQL、JWT 认证、Dapr、软删除与审计，测试无需外部服务。详见 [template/Content/README.md](template/Content/README.md)。

### 方式二：手动集成

1. 安装核心包：

```bash
dotnet add package MSFramework.AspNetCore
dotnet add package MSFramework.Ef.MySql   # 或 MSFramework.Ef.PostgreSql / Ef.SqlServer
```

2. 定义聚合根（领域层）：

```csharp
using MicroserviceFramework.Domain;
using MongoDB.Bson;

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

3. 定义 DbContext 并注册服务（组合根）：

```csharp
using MicroserviceFramework.Ef;
using Microsoft.EntityFrameworkCore;

public class OrderingContext(DbContextOptions<OrderingContext> options)
    : DbContextBase(options)
{
    protected override void ApplyConfiguration(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyAuditingConfiguration();
    }
}
```

```csharp
// DbContext：自动从 "DbContexts" 配置节点读取连接设置
services.AddDbContextPool<OrderingContext>(configuration, (settings, provider, x) =>
{
    x.UseMySql(ServerVersion.AutoDetect(settings.ConnectionString), y => y.Load(settings));
    // PostgreSQL: x.UseNpgsql(y => y.Load(settings));
});

// 框架服务
services.AddMicroserviceFramework(builder =>
{
    builder.UseAspNetCoreExtension();        // Web 扩展
    builder.UseScopeServiceProvider();      // 请求级 Scope
    builder.UseAutoMapperObjectAssembler();  // 对象映射
    builder.UseLocalEventPublisher();        // 本地事件
    builder.UseEntityFramework();            // 仓储、工作单元
    builder.UseEfAuditing<OrderingContext>(); // 审计与业务同事务
}, "Ordering");

// MVC 过滤器：工作单元、审计、全局异常、响应包装
services.AddControllers(x =>
{
    x.Filters.AddUnitOfWork();
    x.Filters.AddAudit();
    x.Filters.AddGlobalException();
    x.Filters.AddResponseWrapper();
});
```

`appsettings.json`：

```json
{
  "DbContexts": [
    {
      "DbContextTypeName": "Ordering.Infrastructure.OrderingContext, Ordering.Infrastructure",
      "DatabaseType": "mysql",
      "ConnectionString": "..."
    }
  ]
}
```

4. 在控制器中使用仓储与工作单元：

```csharp
[Route("api/v1.0/products")]
[ApiController]
public class ProductController(IRepository<Product, string> productRepository, IUnitOfWork unitOfWork)
    : ApiControllerBase
{
    [HttpPost]
    public async Task<string> Create(CreateProductDto dto)
    {
        var product = Product.Create(dto.Name, dto.Price);
        await productRepository.AddAsync(product);
        await unitOfWork.SaveChangesAsync();
        return product.Id;
    }
}
```

响应会被自动包装为统一的 `ApiResult` 格式，异常由全局异常过滤器统一处理。

## 领域建模规范

使用框架做领域建模前，建议先阅读 [docs/domain-modeling-and-ef-mapping.md](docs/domain-modeling-and-ef-mapping.md)。核心规则：

1. **聚合之间只使用 Id 引用**（单个 Id 或关联表），不配置跨聚合的可变导航；
2. **需要历史值时使用快照**，快照随聚合持久化；
3. `OwnsOne` / `OwnsMany` 表示"共享生命周期（值对象）"，聚合内实体仍用普通 `HasOne` / `HasMany` 映射。

## 示例项目

[src/Sample](src/Sample) 是一个完整的 DDD 示例（订单系统）：Domain / Application / Infrastructure / API 四层 + Dapr 集成，框架自身的测试大量复用该示例。

```bash
# 直接运行（需自行准备数据库连接）
dotnet run --project src/Sample/Ordering.API

# 使用 Dapr 运行（本地开发）
dapr run -f dapr.yaml
curl -v -X POST 'http://localhost:5001/api/v1.0/orders/createTest' -H 'Content-Type: application/json'
```

## 文档

| 文档 | 内容 |
|---|---|
| [docs/usage-guide.md](docs/usage-guide.md) | **使用说明书**：API 合同、配置参考、常见错误清单（供 AI 智能体导入） |
| [docs/domain-modeling-and-ef-mapping.md](docs/domain-modeling-and-ef-mapping.md) | 聚合建模与 EF Core 映射规范 |
| [docs/audit-sensitive-field-redaction-plan.md](docs/audit-sensitive-field-redaction-plan.md) | 审计实体属性脱敏（`AuditRedactAttribute`） |
| [src/MSFramework/LocalEvent/readme.md](src/MSFramework/LocalEvent/readme.md) | 本地事件通道的可靠性语义与配置 |
| [template/Content/README.md](template/Content/README.md) | 项目模板的使用、迁移、Dapr 与容器部署 |

## 构建与测试

```bash
dotnet build                                    # 构建解决方案
dotnet test tests/MSFramework.Tests/MSFramework.Tests.csproj              # 核心单元测试
dotnet test tests/MSFramework.AspNetCore.Test/MSFramework.AspNetCore.Test.csproj  # Web 集成测试
```

测试使用 EF InMemory / Sqlite，无需外部数据库或消息队列。修改 `template/` 或框架打包相关代码后，运行模板端到端验证：

```bash
bash tests/verify-template.sh   # 需要 python3 与网络，可访问 nuget.org
```

## 版本与发布

- 版本号统一在 `version.props` 的 `PackageVersion` 管理；**同时**需更新 `template/Content/Directory.Packages.props` 中的 `MSFrameworkVersion`，两者由 `tests/verify-template.sh` 强制校验一致。
- 发布 NuGet：`publish.sh`（需 `NUGET_SERVER` / `NUGET_KEY` 环境变量），各包装脚本对应不同源：`publish_nuget_packages.sh`（nuget.org）、`publish_pt.sh` / `publish_tp.sh`（Gitea）、`publish_my_packages.sh`（Coding）。
- 发布模板：`publish_template.sh`（发布前自动执行模板验证）。

## 贡献

欢迎 Issue 与 PR。提交信息使用 Conventional Commits 风格（如 `feat(Ef): ...`、`fix: ...`）。

## License

[MIT](LICENSE) © Lewis Zou
