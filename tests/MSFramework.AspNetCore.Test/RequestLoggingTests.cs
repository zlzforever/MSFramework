using System;
using System.Collections.Generic;
using MicroserviceFramework.AspNetCore;
using MicroserviceFramework.AspNetCore.Extensions;
using MicroserviceFramework.AspNetCore.Filters;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace MSFramework.AspNetCore.Test;

/// <summary>验证框架记录请求地址时隐藏常见凭据参数。</summary>
public class RequestLoggingTests
{
    /// <summary>未命中时直接复用原始查询字符串，包括重复参数、无值参数和编码内容。</summary>
    [Theory]
    [InlineData("?")]
    [InlineData("?page=2&page_size=20&sort-by=name&id=1&id=2")]
    [InlineData("?flag&&token&%71=a+b%26c%3D&empty=&")]
    public void Redaction_ReusesUnchangedQuery(string query)
    {
        var request = new DefaultHttpContext { RequestServices = HostRequestServices }.Request;
        request.QueryString = new QueryString(query);

        Assert.Same(query, request.GetRedactedQueryString());
    }

    /// <summary>模拟宿主注入的请求容器：选项未注册时 GetService 返回 null，走默认敏感词。</summary>
    private static readonly ServiceProvider HostRequestServices =
        new ServiceCollection().BuildServiceProvider();

    /// <summary>选项未注册时仍使用默认规则，只替换敏感值，保留原始编码、顺序和空分隔段。</summary>
    [Fact]
    public void Redaction_ReplacesOnlySensitiveValues_WhenOptionsNotRegistered()
    {
        var request = new DefaultHttpContext { RequestServices = HostRequestServices }.Request;
        request.QueryString = new QueryString(
            "?token=&&id=1&ACCESS%5fKey=%61bcdefgh%69&flag&id=2&q=a+b%26c%3D&token=x=y&api-key=%61bcdefgh&");

        Assert.Equal("?token=[REDACTED]&&id=1&ACCESS%5fKey=ab[REDACTED]hi&flag&id=2&q=a+b%26c%3D&token=[REDACTED]&api-key=[REDACTED]&",
            request.GetRedactedQueryString());
    }

    /// <summary>各宿主独立配置匹配规则，忽略空白和规范化后为空的关键词。</summary>
    [Theory]
    [InlineData("user-pin", "?user_PIN=[REDACTED]&page=1")]
    [InlineData("_-", "?user_PIN=1234&page=1")]
    public void Redaction_UsesOnlyConfiguredKeywords(string keyword, string expected)
    {
        using var services = new ServiceCollection().Configure<RequestLoggingOptions>(options =>
        {
            options.SensitiveNames.Clear();
            options.SensitiveNames.Add(" ");
            options.SensitiveNames.Add(keyword);
        }).BuildServiceProvider();
        var request = new DefaultHttpContext { RequestServices = services }.Request;
        request.QueryString = new QueryString("?user_PIN=1234&page=1");

        Assert.Equal(expected, request.GetRedactedQueryString());
    }

    /// <summary>验证大小写、编码、重复参数及普通参数在异常日志中的处理。</summary>
    [Fact]
    public void ExceptionFilter_RedactsUrlWithoutChangingRequest()
    {
        var http = new DefaultHttpContext { RequestServices = HostRequestServices };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("example.test");
        http.Request.Path = "/orders";
        http.Request.QueryString = new QueryString("?%74oken=one&TOKEN=two&access-key=three&auth=four&sign=five&page=2");
        var context = new ExceptionContext(
            new ActionContext(http, new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>())
        {
            Exception = new InvalidOperationException("failure")
        };
        var logger = new CaptureLogger();

        new GlobalExceptionFilter(logger).OnException(context);

        var message = Assert.Single(logger.Messages);
        Assert.DoesNotContain("one", message);
        Assert.DoesNotContain("two", message);
        Assert.DoesNotContain("three", message);
        Assert.DoesNotContain("four", message);
        Assert.DoesNotContain("five", message);
        Assert.Contains("page=2", message);
        Assert.Contains("%74oken=one", http.Request.QueryString.Value);
    }

    /// <summary>自定义关键词去重且参与脱敏，长值保留首尾线索，短值和不安全边缘字符完全隐藏。</summary>
    [Fact]
    public void Redaction_UsesConfiguredNamesAndMasksValues()
    {
        var services = new ServiceCollection();
        services.Configure<RequestLoggingOptions>(options =>
        {
            options.SensitiveNames.Add("credential");
            options.SensitiveNames.Add("CREDENTIAL");
        });
        using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptions<RequestLoggingOptions>>().Value;
        Assert.Equal(8, options.SensitiveNames.Count);
        var http = new DefaultHttpContext { RequestServices = provider };
        http.Request.Scheme = "https";
        http.Request.Host = new HostString("example.test", 8443);
        http.Request.PathBase = "/应用";
        http.Request.Path = "/订单";
        http.Request.QueryString = new QueryString("?user_credential=abcdefghij&token=short&secret=%3Cabcdefgh%3E&page=2");

        var url = http.Request.GetRedactedDisplayUrl();

        Assert.Equal("https://example.test:8443/应用/订单?user_credential=ab[REDACTED]ij&token=[REDACTED]&secret=[REDACTED]&page=2", url);
    }

    /// <summary>捕获异常过滤器的格式化日志。</summary>
    private sealed class CaptureLogger : ILogger<GlobalExceptionFilter>
    {
        public List<string> Messages { get; } = [];

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter)
        {
            Messages.Add(formatter(state, exception));
        }
    }
}
