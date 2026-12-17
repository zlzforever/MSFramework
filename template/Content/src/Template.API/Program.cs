using System.Security.Claims;
using MicroserviceFramework;
using MicroserviceFramework.AspNetCore;
using MicroserviceFramework.AspNetCore.Filters;
using MicroserviceFramework.AspNetCore.Mvc.ModelBinding;
using MicroserviceFramework.Ef;
using MicroserviceFramework.Extensions.DependencyInjection;
using MicroserviceFramework.LocalEvent;
using MicroserviceFramework.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Prometheus;
using Serilog;
using Template.Infrastructure;

namespace Template.API;

/// <summary>API 组合根，使用单一 WebApplicationBuilder 注册框架与业务依赖。</summary>
public partial class Program
{
    private const string CorsPolicy = "Frontend";

    /// <summary>启动 HTTP 宿主，配置由默认 JSON、User Secrets 和环境变量提供。</summary>
    /// <param name="args">标准 ASP.NET Core 命令行配置参数。</param>
    /// <returns>宿主停止时完成的任务。</returns>
    /// <exception cref="InvalidOperationException">数据库或认证配置缺失时抛出。</exception>
    public static async Task Main(string[] args)
    {
        var builder = CreateWebApplicationBuilder(args);
        await using var app = builder.Build();

        if (app.Environment.IsDevelopment())
        {
            app.UseDeveloperExceptionPage();
        }

        app.UseRouting();
        app.UseCors(CorsPolicy);
        var healthCheckPath = Environment.GetEnvironmentVariable("HEALTH_CHECK_PATH") ?? "/healthz";
        app.MapHealthChecks(healthCheckPath).AllowAnonymous();
        app.UseAuthorization();
        app.UseCloudEvents();
        // 发现端点供 sidecar 本机访问，部署网关必须禁止外部访问 /dapr/subscribe。
        app.MapSubscribeHandler();
        app.MapControllers();
        app.MapMetrics();
        app.UseMicroserviceFramework();

        await app.RunAsync();
    }

    /// <summary>构建运行时与 EF 设计时共享的服务注册，不连接数据库或自动探测服务器版本。</summary>
    /// <param name="args">命令行参数，不允许为空。</param>
    /// <returns>已注册所有应用服务的构建器。</returns>
    /// <exception cref="ArgumentNullException">参数数组为空。</exception>
    /// <exception cref="InvalidOperationException">所需配置缺失。</exception>
    public static WebApplicationBuilder CreateWebApplicationBuilder(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);
        var builder = WebApplication.CreateBuilder(args);
        builder.WebHost.ConfigureKestrel((_, options) =>
        {
            // Handle requests up to 500 MB
            options.Limits.MaxRequestBodySize = 1024288000;
            options.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(10);
            options.Limits.RequestHeadersTimeout = TimeSpan.FromMinutes(20);
        });

        builder.AddSerilog();
        builder.Host.UseSerilog();

        // adds an authorization policy to make sure the token is for scope 'api1'
        var apiName = builder.Configuration["ApiName"];
        if (string.IsNullOrEmpty(apiName))
        {
            throw new MicroserviceFrameworkException("ApiName is null or empty");
        }

        var services = builder.Services;
        var configuration = builder.Configuration;

        builder.AddCache();
        services.AddHttpContextAccessor();
        services.AddControllers(options =>
            {
                options.Filters.AddGlobalException().AddAudit().AddUnitOfWork().AddResponseWrapper();
                options.ModelBinderProviders.Insert(0, new ObjectIdModelBinderProvider());
                options.ModelBinderProviders.Insert(0, new EnumerationModelBinderProvider());
            })
            .ConfigureInvalidModelStateResponse()
            .AddJsonOptions(options => options.JsonSerializerOptions.AddDefaultConverters())
            .AddDapr();

        services.AddRouting(x => { x.LowercaseUrls = true; });
        services.AddHealthChecks();
        builder.AddDbContextPool();
        var authenticationSchemes = builder.AddAuthentication(apiName);
        // 注册授权策略
        services.AddAuthorization(options =>
        {
            options.AddDapr();
            options.AddPolicy("Api", policy =>
            {
                policy.AddAuthenticationSchemes(authenticationSchemes);
                policy.RequireAuthenticatedUser();
                policy.RequireAssertion(context => HasScope(context.User, apiName));
            });
        });

        services.AddMicroserviceFramework(b =>
        {
            b.UseDependencyInjectionLoader();
            b.UseOptionsType(builder.Configuration);
            b.UseAspNetCoreExtension();
            b.UseLocalEventPublisher();
            b.UseEntityFramework();
            b.UseEfAuditing<TemplateDbContext>();
            b.UseScopeServiceProvider();
        }, "Template");

        services.AddCors(option =>
        {
            option.AddPolicy(CorsPolicy, policy =>
                policy.AllowAnyMethod()
                    .WithOrigins(configuration.GetSection("Cors:AllowedOrigins").Get<string[]>() ?? [])
                    .AllowAnyHeader()
                    .WithExposedHeaders("x-suggested-filename")
                    .AllowCredentials().SetPreflightMaxAge(TimeSpan.FromDays(30))
            );
        });

        return builder;
    }

    private static bool HasScope(ClaimsPrincipal user, string requiredScope)
    {
        foreach (var claim in user.Claims)
        {
            if (!string.Equals(claim.Type, "scope", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 快速路径：单个 scope 直接匹配
            if (claim.Value == requiredScope)
            {
                return true;
            }

            // 兼容空格分隔的多个 scope
            var value = claim.Value.AsSpan();
            foreach (var range in value.Split(' '))
            {
                if (value[range].SequenceEqual(requiredScope.AsSpan()))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
