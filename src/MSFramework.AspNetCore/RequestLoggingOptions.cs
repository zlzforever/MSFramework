using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;

namespace MicroserviceFramework.AspNetCore;

/// <summary>
/// 控制框架审计和异常日志中查询参数的脱敏；应在宿主启动时配置，运行期间不应修改。
/// </summary>
public sealed class RequestLoggingOptions
{
    private readonly Lazy<SearchValues<string>> _sensitiveKeywords;

    /// <summary>首次匹配时读取宿主配置，为每份配置构建一次忽略大小写的多关键词匹配器。</summary>
    public RequestLoggingOptions()
    {
        _sensitiveKeywords = new Lazy<SearchValues<string>>(() => SearchValues.Create(SensitiveNames
            .Where(keyword => !string.IsNullOrWhiteSpace(keyword))
            .Select(keyword => keyword.Replace("_", "").Replace("-", ""))
            .Where(keyword => keyword.Length > 0)
            .ToArray(), StringComparison.OrdinalIgnoreCase));
    }

    internal SearchValues<string> SensitiveKeywords => _sensitiveKeywords.Value;

    /// <summary>
    /// 敏感参数名关键词集合，默认包含常见凭据名称；比较不区分大小写，相同关键词自动去重。
    /// 匹配时忽略参数名和关键词中的下划线及连字符，并按包含关系匹配。
    /// 空白关键词会被忽略。
    /// </summary>
    public HashSet<string> SensitiveNames { get; } = new(StringComparer.OrdinalIgnoreCase)
    {
        "token", "sign", "access_key", "auth", "password", "secret", "api_key"
    };
}
