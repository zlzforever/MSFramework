using System;
using System.Collections.Generic;
using MicroserviceFramework.Ef;
using MicroserviceFramework.Ef.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace MSFramework.Tests;

/// <summary>
/// DbContextSettings 配置解析回归测试。
/// 重点覆盖列表（数组）格式：旧实现用 <c>Type.GetType</c> 解析 DbContextTypeName——
/// 它只搜索调用程序集与核心库，用户应用程序集里的 DbContext 类型恒返回 null，
/// 导致列表格式永不匹配并误抛"未找到配置"；修复后按类型全名（FullName）字符串比较，
/// 与字典格式（Key = 类型全名）同一约定，并兼容程序集限定名写法。
/// </summary>
public class DbContextSettingsExtensionsTests
{
    /// <summary>测试用空 DbContext（仅用于 typeof 匹配，不实例化、不建模型）</summary>
    private sealed class FakeContext : DbContextBase
    {
        /// <summary>构造测试上下文（不参与任何数据库操作）</summary>
        public FakeContext()
            : base(new DbContextOptionsBuilder<FakeContext>().Options)
        {
        }

        /// <summary>测试场景无实体映射，空实现</summary>
        /// <param name="modelBuilder">模型构建器</param>
        protected override void ApplyConfiguration(ModelBuilder modelBuilder)
        {
        }
    }

    /// <summary>构建包含 DbContexts 配置节的内存配置</summary>
    /// <param name="entries">配置键值对（键为相对 DbContexts 节的完整路径）</param>
    /// <returns>配置实例</returns>
    private static IConfiguration BuildConfiguration(params (string Key, string Value)[] entries)
    {
        var data = new Dictionary<string, string>();
        foreach (var (key, value) in entries)
        {
            data[$"DbContexts:{key}"] = value;
        }

        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    [Fact]
    public void DictFormat_MatchesContextByFullNameKey()
    {
        var configuration = BuildConfiguration(
            ($"{typeof(FakeContext).FullName}:DatabaseType", "PostgreSql"),
            ($"{typeof(FakeContext).FullName}:TablePrefix", "t_"));

        var settings = configuration.GetDbContextSettings<FakeContext>();

        Assert.Equal(typeof(FakeContext).FullName, settings.DbContextTypeName);
        Assert.Equal("PostgreSql", settings.DatabaseType);
        Assert.Equal("t_", settings.TablePrefix);
    }

    [Fact]
    public void ListFormat_MatchesContextByFullName()
    {
        // 旧实现 Type.GetType 对应用层类型返回 null，此格式此前永远匹配失败
        var configuration = BuildConfiguration(
            ("0:DbContextTypeName", typeof(FakeContext).FullName!),
            ("0:DatabaseType", "MySql"));

        var settings = configuration.GetDbContextSettings<FakeContext>();

        Assert.Equal(typeof(FakeContext).FullName, settings.DbContextTypeName);
        Assert.Equal("MySql", settings.DatabaseType);
    }

    [Fact]
    public void ListFormat_MatchesContextByAssemblyQualifiedName()
    {
        // 兼容完整程序集限定名写法（旧 Type.GetType 本可解析 AQN，修复后保留该能力）
        var configuration = BuildConfiguration(
            ("0:DbContextTypeName", typeof(FakeContext).AssemblyQualifiedName!),
            ("0:DatabaseType", "SqlServer"));

        var settings = configuration.GetDbContextSettings<FakeContext>();

        Assert.Equal("SqlServer", settings.DatabaseType);
    }

    [Fact]
    public void ListFormat_MatchesContextByShortAssemblyQualifiedName()
    {
        // 兼容短形式程序集限定名 "Type, AssemblyName"（样例 API 的 appsettings.Development.json 即此写法）
        var shortQualifiedName =
            $"{typeof(FakeContext).FullName}, {typeof(FakeContext).Assembly.GetName().Name}";
        var configuration = BuildConfiguration(
            ("0:DbContextTypeName", shortQualifiedName),
            ("0:DatabaseType", "PostgreSql"));

        var settings = configuration.GetDbContextSettings<FakeContext>();

        Assert.Equal("PostgreSql", settings.DatabaseType);
    }

    [Fact]
    public void ListFormat_SingleEntryWithoutTypeName_IsUsedAsDefault()
    {
        var configuration = BuildConfiguration(
            ("0:DatabaseType", "PostgreSql"));

        var settings = configuration.GetDbContextSettings<FakeContext>();

        Assert.Equal(typeof(FakeContext).FullName, settings.DbContextTypeName);
        Assert.Equal("PostgreSql", settings.DatabaseType);
    }

    [Fact]
    public void ListFormat_SingleEntryWithWrongTypeName_Throws()
    {
        // 显式指定了错误的类型名：不能按"未指定 TypeName 的默认配置"兜底，必须显式失败
        var configuration = BuildConfiguration(
            ("0:DbContextTypeName", "Not.Exist.Context"),
            ("0:DatabaseType", "PostgreSql"));

        Assert.Throws<InvalidOperationException>(() => configuration.GetDbContextSettings<FakeContext>());
    }

    [Fact]
    public void MissingConfiguration_Throws()
    {
        var configuration = BuildConfiguration();

        Assert.Throws<InvalidOperationException>(() => configuration.GetDbContextSettings<FakeContext>());
    }
}
