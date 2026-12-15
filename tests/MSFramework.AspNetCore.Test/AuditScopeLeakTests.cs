using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using MicroserviceFramework.Application;
using MicroserviceFramework.AspNetCore;
using MicroserviceFramework.AspNetCore.Filters;
using MicroserviceFramework.Auditing;
using MicroserviceFramework.Auditing.Model;
using MicroserviceFramework.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using ISession = MicroserviceFramework.Application.ISession;

namespace MSFramework.AspNetCore.Test;

/// <summary>验证审计与业务共用请求会话，缺少会话或配置时仍可提交业务。</summary>
public class AuditScopeLeakTests
{
    [Fact]
    public async Task AuditUsesIdentityLoadedByRequestMiddleware()
    {
        var unitOfWork = new FakeUnitOfWork();
        using var server = CreateServer(unitOfWork, true, true);
        using var client = server.CreateClient();
        using var response = await client.PostAsync("/audit-leak/ok", null);

        response.EnsureSuccessStatusCode();
        var operation = Assert.Single(unitOfWork.SavedOperations);
        Assert.NotNull(operation);
        Assert.Equal("u1", operation.CreatorId);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task MissingSessionOrOptions_SavesWithoutAudit(bool registerSession, bool registerOptions)
    {
        var unitOfWork = new FakeUnitOfWork();
        using var server = CreateServer(unitOfWork, registerSession, registerOptions);
        using var client = server.CreateClient();
        using var response = await client.PostAsync("/audit-leak/ok", null);

        response.EnsureSuccessStatusCode();
        Assert.Null(Assert.Single(unitOfWork.SavedOperations));
    }

    private static TestServer CreateServer(FakeUnitOfWork unitOfWork, bool registerSession, bool registerOptions)
    {
        return new TestServer(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddControllers(x => x.Filters.AddUnitOfWork().AddAudit())
                    .AddApplicationPart(typeof(AuditLeakController).Assembly);
                services.AddScoped<IUnitOfWork>(_ => unitOfWork);
                if (registerSession)
                {
                    services.AddHttpContextAccessor();
                    services.AddScoped<ISession>(sp => HttpSession.Create(sp.GetRequiredService<IHttpContextAccessor>()));
                }

                if (registerOptions)
                {
                    services.AddSingleton(new AuditingOptions { ContextType = typeof(object) });
                }
            })
            .Configure(app =>
            {
                app.Use(async (context, next) =>
                {
                    context.RequestServices.GetService<ISession>()?.Load(new FakeSession());
                    await next();
                });
                app.UseRouting();
                app.UseEndpoints(builder => builder.MapControllers());
            }));
    }
}

/// <summary>审计请求作用域测试专用控制器。</summary>
[ApiController]
[Route("audit-leak")]
public class AuditLeakController : ControllerBase
{
    /// <summary>正常完成的写请求</summary>
    /// <returns>空响应</returns>
    [HttpPost("ok")]
    public IActionResult Success()
    {
        return Ok();
    }

}

/// <summary>
/// 审计测试用假工作单元（需为 public 以便测试专用 Startup 实例化）。
/// 保证审计过滤器进入审计流程（未注册 IUnitOfWork 时审计直接跳过）。
/// </summary>
public sealed class FakeUnitOfWork : IUnitOfWork
{
    /// <summary>保存完成事件，测试场景不使用</summary>
    public event Func<CancellationToken, ValueTask> SavedChanges;

    /// <summary>每次业务提交时可见的审计操作，未启用审计时记录 null。</summary>
    public List<AuditOperation> SavedOperations { get; } = [];

    /// <summary>记录提交时的审计上下文。</summary>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>已完成的任务</returns>
    public Task SaveChangesAsync(System.Threading.CancellationToken cancellationToken = default)
    {
        SavedOperations.Add(AuditOperationContext.Value);
        return Task.CompletedTask;
    }

    /// <summary>空实现：无托管资源</summary>
    public void Dispose()
    {
    }
}

/// <summary>审计测试用假会话：返回固定用户标识，使审计可完整构建 AuditOperation</summary>
public sealed class FakeSession : ISession
{
    /// <summary>跟踪标识</summary>
    public string TraceIdentifier => "trace-1";

    /// <summary>用户标识</summary>
    public string UserId => "u1";

    /// <summary>用户名</summary>
    public string UserName => "user1";

    /// <summary>用户邮箱</summary>
    public string Email => "u1@example.com";

    /// <summary>用户电话</summary>
    public string PhoneNumber => "13800000000";

    /// <summary>用户显示名称</summary>
    public string UserDisplayName => "用户一";

    /// <summary>用户角色集合</summary>
    public System.Collections.Generic.IReadOnlyCollection<string> Roles => [];

    /// <summary>用户主体集合</summary>
    public System.Collections.Generic.IReadOnlyCollection<string> Subjects => [];

    /// <summary>按字段返回 null，使设备信息各字段保持未设置</summary>
    /// <param name="field">会话字段</param>
    /// <returns>null</returns>
    public string GetValue(SessionField field)
    {
        return null;
    }

    /// <summary>空实现：测试场景不加载会话</summary>
    /// <param name="session">源会话</param>
    public void Load(ISession session)
    {
    }
}
