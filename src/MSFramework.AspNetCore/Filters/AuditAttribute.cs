using System;
using System.Globalization;
using System.Threading.Tasks;
using MicroserviceFramework.Application;
using MicroserviceFramework.AspNetCore.Extensions;
using MicroserviceFramework.Auditing;
using MicroserviceFramework.Auditing.Model;
using MicroserviceFramework.Domain;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ISession = MicroserviceFramework.Application.ISession;

namespace MicroserviceFramework.AspNetCore.Filters;

/// <summary>
/// Audit 先于 UnitOfWork 执行；审计操作由 <see cref="AuditOperationContext"/>（AsyncLocal）随执行流承载，
/// 供 DbContextBase 默认保存流程（ApplyConcepts 之后、提交之前）收集变更实体。
/// <para>
/// 审计配置（<see cref="AuditingOptions"/>，如 EF 审计）由业务 DbContext
/// 在 SaveChanges 内附加并提交，与业务变更同事务：业务失败则审计一起回滚。
/// </para>
/// 如业务代码提前保存，之后发生的请求异常不会撤销已提交的事务。
/// </summary>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
internal class AuditAttribute(ILogger<AuditAttribute> logger) : ActionFilterAttribute
{
    /// <summary>
    /// 使用当前请求的会话创建审计操作，供工作单元提交时读取，动作阶段结束后清理审计上下文。
    /// </summary>
    /// <param name="context">Action 执行上下文</param>
    /// <param name="next">Action 执行委托，调用后进入后续过滤器与 Action 本体</param>
    public override async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        logger.LogDebug("开始执行审计过滤器");

        var httpContext = context.HttpContext;
        var services = httpContext.RequestServices;
        if (!Constants.CommandMethods.Contains(httpContext.Request.Method) ||
            services.GetService<IUnitOfWork>() == null ||
            services.GetService<AuditingOptions>() is not { } auditingOptions)
        {
            await next();
            return;
        }

        if (auditingOptions.ContextType == null)
        {
            throw new InvalidOperationException(
                "审计配置必须提供承载业务与审计的业务上下文类型（ContextType），以同事务提交审计。");
        }

        try
        {
            AuditOperationContext.ContextType = auditingOptions.ContextType;
            AuditOperationContext.Value = CreateAuditOperation(context, DateTimeOffset.Now);

            await next();
        }
        finally
        {
            AuditOperationContext.Value = null;
            AuditOperationContext.ContextType = null;
            logger.LogDebug("审计过滤器执行完成， 清理审计上下文");
        }
    }

    /// <summary>
    /// 从请求会话读取用户和设备信息，包含中间件通过 ISession.Load 设置的身份。
    /// </summary>
    /// <param name="context">Action 执行上下文</param>
    /// <param name="creationTime">审计记录创建时间</param>
    /// <returns>审计操作，会话缺失时返回 null</returns>
    private AuditOperation CreateAuditOperation(ActionExecutingContext context, DateTimeOffset creationTime)
    {
        var httpContext = context.HttpContext;
        var session = httpContext.RequestServices.GetService<ISession>();
        if (session == null)
        {
            logger.LogWarning("未注册 ISession，跳过审计");
            return null;
        }

        var ua = httpContext.Request.Headers["User-Agent"].ToString();
        var ip = context.GetRemoteIpAddress();
        var queryString = httpContext.Request.GetRedactedQueryString();
        var path = httpContext.Request.PathBase.Add(httpContext.Request.Path).Value;

        var auditedOperation = new AuditOperation(path, ua, ip,
            session.GetValue(SessionField.DeviceModel),
            session.GetValue(SessionField.DeviceId),
            ParseDecimal(session.GetValue(SessionField.Latitude)),
            ParseDecimal(session.GetValue(SessionField.Longitude)),
            session.TraceIdentifier ?? httpContext.TraceIdentifier,
            httpContext.Request.Method)
        {
            QueryString = queryString.Length > 0 ? queryString : null,
            IMEI = session.GetValue(SessionField.IMEI),
            Platform = session.GetValue(SessionField.Platform),
            Altitude = ParseFloat(session.GetValue(SessionField.Altitude)),
            Screen = session.GetValue(SessionField.Screen),
            Battery = ParseInt(session.GetValue(SessionField.Battery)),
            Signal = ParseInt(session.GetValue(SessionField.Signal)),
            OSVersion = session.GetValue(SessionField.OSVersion),
            Accuracy = ParseFloat(session.GetValue(SessionField.Accuracy)),
            Bearing = ParseFloat(session.GetValue(SessionField.Bearing)),
            Orientation = ParseFloat(session.GetValue(SessionField.Orientation)),
            LocationSource = session.GetValue(SessionField.LocationSource),
            Emulator = ParseBool(session.GetValue(SessionField.Emulator))
        };

        auditedOperation.SetCreation(session.UserId, session.UserDisplayName, creationTime);

        return auditedOperation;
    }

    /// <summary>
    /// 以不变文化解析 decimal，避免客户端区域设置影响数值格式
    /// </summary>
    private static decimal? ParseDecimal(string value)
    {
        return decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;
    }

    /// <summary>
    /// 以不变文化解析 float，避免客户端区域设置影响数值格式
    /// </summary>
    private static float? ParseFloat(string value)
    {
        return float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;
    }

    /// <summary>
    /// 以不变文化解析 int，避免客户端区域设置影响数值格式
    /// </summary>
    private static int? ParseInt(string value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : null;
    }

    /// <summary>
    /// 解析布尔值，解析失败返回 null
    /// </summary>
    private static bool? ParseBool(string value)
    {
        return bool.TryParse(value, out var result) ? result : null;
    }
}
