using System;
using System.Buffers;
using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MicroserviceFramework.AspNetCore.Extensions;

/// <summary>
/// 为审计和日志生成已隐藏敏感查询参数值的请求地址。
/// </summary>
internal static class RequestLoggingExtensions
{
    private const string Mask = "[REDACTED]";
    private const int MinLengthToShowEdges = 9;
    private static readonly RequestLoggingOptions DefaultOptions = new();

    /// <summary>
    /// 获取脱敏后的查询字符串，保留参数顺序及非敏感参数的原始编码。
    /// </summary>
    /// <param name="request">当前 HTTP 请求，不能为 null。</param>
    /// <returns>包含前导问号的查询字符串；没有查询参数时返回空字符串。</returns>
    /// <exception cref="ArgumentNullException">请求为 null。</exception>
    internal static string GetRedactedQueryString(this HttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var query = request.QueryString.Value;
        if (string.IsNullOrEmpty(query))
        {
            return string.Empty;
        }

        // 与框架其他管线组件（UnitOfWork、AuditAttribute）一致按“宿主保证可用”使用：
        // 管线内 RequestServices 必然已注入；未注册 IOptions<RequestLoggingOptions>
        // 时 GetService 返回 null，回退默认敏感词配置
        var options = request.HttpContext.RequestServices
                      .GetService<IOptions<RequestLoggingOptions>>()?.Value
                      ?? DefaultOptions;
        var keywords = options.SensitiveKeywords;
        var body = query.AsSpan(1);
        StringBuilder builder = null;
        var copyFrom = 0;
        foreach (var range in body.Split('&'))
        {
            var part = body[range];
            var separator = part.IndexOf('=');
            if (separator < 0 || !IsSensitiveName(part[..separator], keywords))
            {
                continue;
            }

            // 只替换命中的值，其余片段（含原始编码、重复分隔符等）直接从原串复制。
            var valueStart = range.Start.Value + separator + 1;
            // 限制初始容量，避免为长 Token 预分配与原值等长的缓冲区。
            builder ??= new StringBuilder(Math.Min(query.Length, 256) + Mask.Length).Append('?');
            builder.Append(body[copyFrom..valueStart]);
            AppendRedactedValue(builder, body[valueStart..range.End]);
            copyFrom = range.End.Value;
        }

        return builder == null ? query : builder.Append(body[copyFrom..]).ToString();
    }

    /// <summary>
    /// 获取包含脱敏查询参数的请求显示地址，适合审计和日志记录。
    /// </summary>
    /// <param name="request">当前 HTTP 请求，不能为 null。</param>
    /// <param name="redactedQuery">已脱敏查询字符串；为 null 时由请求生成。</param>
    /// <returns>原始地址中敏感查询参数值已替换的显示地址。</returns>
    /// <exception cref="ArgumentNullException">请求为 null。</exception>
    internal static string GetRedactedDisplayUrl(this HttpRequest request, string redactedQuery = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        return string.Concat(request.Scheme, "://", request.Host.ToString(), request.PathBase.Value,
            request.Path.Value, redactedQuery ?? request.GetRedactedQueryString());
    }

    /// <summary>
    /// 按需解码参数名，忽略下划线和连字符后匹配敏感关键词。
    /// </summary>
    /// <param name="name">原始参数名。</param>
    /// <param name="keywords">已规范化的敏感关键词匹配器。</param>
    /// <returns>参数名包含敏感关键词时返回 true。</returns>
    private static bool IsSensitiveName(ReadOnlySpan<char> name, SearchValues<string> keywords)
    {
        if (name.ContainsAny('%', '+'))
        {
            name = WebUtility.UrlDecode(name.ToString());
        }

        if (!name.ContainsAny('_', '-'))
        {
            return name.ContainsAny(keywords);
        }

        var normalized = name.Length <= 128 ? stackalloc char[name.Length] : new char[name.Length];
        var length = 0;
        foreach (var ch in name)
        {
            if (ch is not ('_' or '-'))
            {
                normalized[length++] = ch;
            }
        }

        return normalized[..length].ContainsAny(keywords);
    }

    /// <summary>
    /// 长值保留最多两个 ASCII 字母或数字作为首尾线索；短值或边缘字符不安全时完全隐藏。
    /// </summary>
    /// <param name="builder">脱敏查询字符串缓冲区。</param>
    /// <param name="value">原始参数值。</param>
    private static void AppendRedactedValue(StringBuilder builder, ReadOnlySpan<char> value)
    {
        if (value.Length >= MinLengthToShowEdges && value.ContainsAny('%', '+'))
        {
            value = WebUtility.UrlDecode(value.ToString());
        }

        if (value.Length < MinLengthToShowEdges ||
            !char.IsAsciiLetterOrDigit(value[0]) || !char.IsAsciiLetterOrDigit(value[1]) ||
            !char.IsAsciiLetterOrDigit(value[^2]) || !char.IsAsciiLetterOrDigit(value[^1]))
        {
            builder.Append(Mask);
            return;
        }

        builder.Append(value[..2]).Append(Mask).Append(value[^2..]);
    }
}
