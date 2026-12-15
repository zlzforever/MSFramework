using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Configuration;

namespace MicroserviceFramework.Ef.Extensions;

/// <summary>
/// <see cref="IConfiguration"/> 扩展，从配置节点解析对应 <see cref="DbContextSettings"/>。
/// 支持两种 JSON 格式：
///   - 对象（推荐）: "DbContexts": { "MyApp.MyContext": { ... } }
///   - 数组（兼容）: "DbContexts": [{ "DbContextTypeName": "MyApp.MyContext", ... }]
/// </summary>
public static class DbContextSettingsExtensions
{
    private const string SectionName = "DbContexts";

    /// <summary>
    /// 从 <c>DbContexts</c> 配置节中获取指定 <typeparamref name="TContext"/> 对应的设置。
    /// 若配置中不包含该类型的条目则抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    public static DbContextSettings GetDbContextSettings<TContext>(this IConfiguration configuration)
        where TContext : DbContextBase
    {
        var typeName = typeof(TContext).FullName!;
        var section = configuration.GetSection(SectionName);

        // 优先：字典格式（Key = 类型全名）
        var dict = section.Get<Dictionary<string, DbContextSettings>>();
        if (dict != null && dict.TryGetValue(typeName, out var settings))
        {
            settings.DbContextTypeName = typeName;
            return settings;
        }

        // 兼容：列表格式。类型匹配按两条路径，与字典格式（Key = 类型全名）保持同一约定：
        // 1) 直接以类型全名（FullName）字符串比较——旧实现用 Type.GetType 解析纯全名，
        //    它只搜索调用程序集（MSFramework.Ef）与核心库，用户应用程序集里的 DbContext
        //    类型恒返回 null，导致列表格式永不匹配、误抛"未找到 xxx 的数据库配置"；
        // 2) Type.GetType 兜底解析——覆盖程序集限定名写法（含短形式
        //    "Type, AssemblyName"，如样例 API 的 appsettings.Development.json，以及完整 AQN），
        //    目标程序集即承载 DbContext 的应用集，运行期必然已加载，可解析成功
        var list = section.Get<List<DbContextSettings>>();
        if (list is { Count: > 0 })
        {
            var match = list.FirstOrDefault(x =>
                x.DbContextTypeName == typeof(TContext).FullName ||
                (x.DbContextTypeName != null &&
                 Type.GetType(x.DbContextTypeName, throwOnError: false) == typeof(TContext)));
            if (match != null)
            {
                return match;
            }

            // 列表中只有一个且未指定 TypeName，视为默认配置
            if (list.Count == 1 && string.IsNullOrEmpty(list[0].DbContextTypeName))
            {
                list[0].DbContextTypeName = typeName;
                return list[0];
            }
        }

        throw new InvalidOperationException(
            $"未找到 {typeName} 的数据库配置。请在 appsettings.json 的 \"{SectionName}\" 节中添加。");
    }
}
