using System;
using System.Threading.Tasks;
using MicroserviceFramework;
using MicroserviceFramework.Application;
using MicroserviceFramework.AspNetCore.Filters;
using MicroserviceFramework.Auditing;
using MicroserviceFramework.Domain;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MSFramework.AspNetCore.Test;

/// <summary>在工作单元提交时观测审计操作，区分动作异常与提交后的结果异常。</summary>
public class AuditExceptionPathTests
{
    private readonly FakeUnitOfWork _unitOfWork = new();

    [Theory]
    [InlineData("throw", 500)]
    [InlineData("friendly", 200)]
    [InlineData("unauthorized", 403)]
    public async Task GlobalExceptionFilter_DoesNotCommit(string action, int statusCode)
    {
        using var server = CreateServer(filters => filters.AddGlobalException());
        using var client = server.CreateClient();
        using var response = await client.PostAsync($"/audit-exc/{action}", null);

        Assert.Equal(statusCode, (int)response.StatusCode);
        Assert.Empty(_unitOfWork.SavedOperations);
    }

    [Fact]
    public async Task UserExceptionFilter_DoesNotCommit()
    {
        using var server = CreateServer(filters => filters.Add<HandlingExceptionFilter>());
        using var client = server.CreateClient();
        using var response = await client.PostAsync("/audit-exc/throw", null);

        Assert.Equal(200, (int)response.StatusCode);
        Assert.Empty(_unitOfWork.SavedOperations);
    }

    [Fact]
    public async Task UnhandledException_DoesNotCommit()
    {
        using var server = CreateServer();
        using var client = server.CreateClient();

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PostAsync("/audit-exc/throw", null));
        Assert.Empty(_unitOfWork.SavedOperations);
    }

    [Fact]
    public async Task ResultStageException_AuditAlreadySaved()
    {
        using var server = CreateServer(filters => filters.AddGlobalException());
        using var client = server.CreateClient();

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.PostAsync("/audit-exc/result-fail", null));
        Assert.NotNull(Assert.Single(_unitOfWork.SavedOperations));
    }

    [Theory]
    [InlineData("ok", true)]
    [InlineData("short-circuit", false)]
    public async Task SuccessCommitsButInnerShortCircuitDoesNot(string action, bool shouldCommit)
    {
        using var server = CreateServer(filters => filters.AddGlobalException());
        using var client = server.CreateClient();
        using var response = await client.PostAsync($"/audit-exc/{action}", null);

        Assert.Equal(200, (int)response.StatusCode);
        if (shouldCommit)
        {
            Assert.NotNull(Assert.Single(_unitOfWork.SavedOperations));
        }
        else
        {
            Assert.Empty(_unitOfWork.SavedOperations);
        }
    }

    private TestServer CreateServer(Action<FilterCollection> configureExceptionFilter = null)
    {
        return new TestServer(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddControllers(x =>
                {
                    x.Filters.AddUnitOfWork().AddAudit().AddResponseWrapper();
                    configureExceptionFilter?.Invoke(x.Filters);
                }).AddApplicationPart(typeof(AuditExceptionController).Assembly);
                services.AddScoped<IUnitOfWork>(_ => _unitOfWork);
                services.AddScoped<ISession>(_ => new FakeSession());
                services.AddSingleton(new AuditingOptions { ContextType = typeof(object) });
            })
            .Configure(app =>
            {
                app.UseRouting();
                app.UseEndpoints(builder => builder.MapControllers());
            }));
    }
}

/// <summary>
/// 结果阶段抛异常过滤器（特性形式，挂在 Action 上）：在 OnResultExecuting 抛出异常，
/// 模拟「审计已保存后响应写出阶段失败」。MVC 不将结果阶段异常路由给异常过滤器，
/// 异常直接传播，此时工作单元已在动作阶段提交。
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public class ResultStageThrowingFilter : Attribute, IResultFilter
{
    /// <summary>结果阶段入口：抛出异常，模拟响应写出阶段失败</summary>
    /// <param name="context">结果执行上下文</param>
    public void OnResultExecuting(ResultExecutingContext context)
    {
        throw new InvalidOperationException("result stage boom");
    }

    /// <summary>结果阶段出口：空实现</summary>
    /// <param name="context">结果已执行上下文</param>
    public void OnResultExecuted(ResultExecutedContext context)
    {
    }
}

/// <summary>短路测试用动作过滤器：在 OnActionExecuting 设置 Result 且不调用 next，模拟内层过滤器短路</summary>
public class ShortCircuitActionFilter : ActionFilterAttribute
{
    /// <summary>
    /// 取最大值保证本过滤器在全局审计过滤器（Order 1002）之后执行：
    /// 只有「内层」过滤器短路（发生在审计过滤器的 next 内部）才是契约定义的
    /// 「成功审计」边界情况；若在审计过滤器之前短路，审计过滤器根本不会执行。
    /// </summary>
    public ShortCircuitActionFilter()
    {
        Order = int.MaxValue;
    }

    /// <summary>设置短路结果，跳过后续过滤器与 Action 本体</summary>
    /// <param name="context">Action 执行上下文</param>
    public override void OnActionExecuting(ActionExecutingContext context)
    {
        context.Result = new ObjectResult("short-circuited");
    }
}

/// <summary>异常路径审计测试专用控制器：提供正常完成、抛异常与短路三条写请求路径</summary>
[ApiController]
[Route("audit-exc")]
public class AuditExceptionController : ControllerBase
{
    /// <summary>正常完成的写请求</summary>
    /// <returns>空响应</returns>
    [HttpPost("ok")]
    public IActionResult Success()
    {
        return Ok();
    }

    /// <summary>抛出异常的写请求，触发异常过滤器处理或异常直接传播</summary>
    /// <returns>恒抛异常，无返回值</returns>
    [HttpPost("throw")]
    public IActionResult Throw()
    {
        throw new InvalidOperationException("boom");
    }

    /// <summary>抛出业务异常的写请求，由全局异常过滤器转换为 200 + ApiResult 响应</summary>
    /// <returns>恒抛业务异常，无返回值</returns>
    [HttpPost("friendly")]
    public IActionResult Friendly()
    {
        throw new MicroserviceFrameworkFriendlyException(40001, "业务异常");
    }

    /// <summary>抛出权限异常的写请求，由全局异常过滤器转换为 403 响应</summary>
    /// <returns>恒抛权限异常，无返回值</returns>
    [HttpPost("unauthorized")]
    public IActionResult ThrowUnauthorized()
    {
        throw new UnauthorizedAccessException("无权访问");
    }

    /// <summary>Action 正常执行并保存审计，结果阶段过滤器抛异常的写请求</summary>
    /// <returns>正常结果，异常由结果阶段过滤器抛出</returns>
    [HttpPost("result-fail")]
    [ResultStageThrowingFilter]
    public IActionResult ResultFail()
    {
        return Ok();
    }

    /// <summary>被短路过滤器拦截的写请求：Action 本体不会执行</summary>
    /// <returns>恒抛异常，短路后不会执行到</returns>
    [HttpPost("short-circuit")]
    [ShortCircuitActionFilter]
    public IActionResult ShortCircuit()
    {
        throw new InvalidOperationException("不应执行到此");
    }
}

/// <summary>
/// 用户自定义异常过滤器（模拟第三方异常过滤器）：处理 <see cref="InvalidOperationException"/>
/// 并设置统一响应，用于验证「用户自定义异常过滤器处理异常时审计不保存」的场景
/// </summary>
public class HandlingExceptionFilter : IExceptionFilter
{
    /// <summary>处理 InvalidOperationException，标记已处理并返回 200 响应</summary>
    /// <param name="context">异常上下文</param>
    public void OnException(ExceptionContext context)
    {
        if (context.Exception is InvalidOperationException)
        {
            context.Result = new ObjectResult("handled-by-user-filter");
            context.ExceptionHandled = true;
        }
    }
}
