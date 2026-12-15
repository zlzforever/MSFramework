using System;
using System.Linq;
using System.Collections.Generic;
using System.Threading.Tasks;
using MicroserviceFramework;
using MicroserviceFramework.Domain;
using MicroserviceFramework.Ef;
using MicroserviceFramework.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MSFramework.Tests;

/// <summary>
/// 主上下文单一事实来源回归测试：
/// <see cref="EfUnitOfWork"/> 以 <see cref="DbContextSettings.IsPrimary"/> 判定主（可写）上下文
/// （未显式配置时回退为第一个），提交目标与迁移目标共用同一判定，
/// 避免多上下文应用中"迁移落到 A 库、业务提交写到 B 库"的 schema 错位
/// </summary>
public class EfUnitOfWorkPrimaryContextTests
{
    /// <summary>
    /// 上下文 A 的实体（非主上下文，按约定只读）
    /// </summary>
    public class EntityA : CreationAggregateRoot<string>
    {
        public EntityA(string id) : base(id)
        {
        }
    }

    /// <summary>
    /// 上下文 B 的实体（主上下文，参与提交）
    /// </summary>
    public class EntityB : CreationAggregateRoot<string>
    {
        public EntityB(string id) : base(id)
        {
        }
    }

    public class PrimaryContextA(DbContextOptions<PrimaryContextA> options) : DbContextBase(options)
    {
        public DbSet<EntityA> Entities => Set<EntityA>();

        protected override void ApplyConfiguration(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<EntityA>(builder => builder.Property(x => x.Id).HasMaxLength(36).IsRequired());
        }
    }

    public class PrimaryContextB(DbContextOptions<PrimaryContextB> options) : DbContextBase(options)
    {
        public DbSet<EntityB> Entities => Set<EntityB>();

        protected override void ApplyConfiguration(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<EntityB>(builder => builder.Property(x => x.Id).HasMaxLength(36).IsRequired());
        }
    }

    /// <summary>
    /// 测试用实体配置查找器：EntityA → 上下文 A，EntityB → 上下文 B
    /// </summary>
    private sealed class TestEntityConfigurationTypeFinder : IEntityConfigurationTypeFinder
    {
        private static readonly System.Collections.Generic.Dictionary<Type, Type> EntityToDbContext = new()
        {
            [typeof(EntityA)] = typeof(PrimaryContextA),
            [typeof(EntityB)] = typeof(PrimaryContextB)
        };

        public System.Collections.Generic.IEnumerable<IEntityTypeConfiguration> GetEntityTypeConfigurations(
            Type dbContextType) => [];

        public Type GetDbContextTypeForEntity(Type entityType) =>
            EntityToDbContext.TryGetValue(entityType, out var contextType) ? contextType : null;

        public System.Collections.Generic.IEnumerable<Type> GetAllDbContextTypes() =>
            EntityToDbContext.Values.Distinct();

        public bool HasDbContextForEntity<T>() => EntityToDbContext.ContainsKey(typeof(T));
    }

    /// <summary>
    /// 测试用作用域服务提供程序
    /// </summary>
    private sealed class TestScopeServiceProvider(IServiceProvider serviceProvider) : IScopeServiceProvider
    {
        public T GetService<T>() => serviceProvider.GetService<T>();
    }

    /// <summary>
    /// 构建双上下文测试宿主，各上下文挂载独立的 DbContextSettings（经 options 扩展注入）
    /// </summary>
    /// <param name="settingsA">上下文 A 的设置</param>
    /// <param name="settingsB">上下文 B 的设置</param>
    /// <returns>(服务提供器, 释放委托)</returns>
    private static (ServiceProvider Provider, Action Dispose) CreateHost(
        DbContextSettings settingsA, DbContextSettings settingsB, ILoggerProvider loggerProvider = null)
    {
        var connectionA = new SqliteConnection("DataSource=:memory:");
        connectionA.Open();
        var connectionB = new SqliteConnection("DataSource=:memory:");
        connectionB.Open();

        var services = new ServiceCollection();
        if (loggerProvider != null)
        {
            services.AddLogging(builder => builder.AddProvider(loggerProvider));
        }
        services.AddSingleton<IEntityConfigurationTypeFinder>(new TestEntityConfigurationTypeFinder());
        services.AddDbContext<PrimaryContextA>(options =>
        {
            options.UseSqlite(connectionA);
            ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(settingsA);
        });
        services.AddDbContext<PrimaryContextB>(options =>
        {
            options.UseSqlite(connectionB);
            ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(settingsB);
        });
        services.AddEntityFrameworkExtension();

        // EF 的 this.GetService<T>() 对未注册服务会抛出而非返回 null：
        // 按既有回归测试模式，先建根容器再挂 TestScopeServiceProvider 后重建
        var rootProvider = services.BuildServiceProvider();
        services.AddSingleton<IScopeServiceProvider>(new TestScopeServiceProvider(rootProvider));
        var provider = services.BuildServiceProvider();

        provider.GetRequiredService<PrimaryContextA>().Database.EnsureCreated();
        provider.GetRequiredService<PrimaryContextB>().Database.EnsureCreated();

        return (provider, () =>
        {
            connectionA.Dispose();
            connectionB.Dispose();
            provider.Dispose();
        });
    }

    private static DbContextSettings CreateSettings(bool isPrimary, bool isWritable = false) =>
        new()
        {
            UseUnderScoreCase = true,
            DatabaseType = "Sqlite",
            IsPrimary = isPrimary,
            IsWritable = isWritable
        };

    /// <summary>记录工作单元的告警，供主从上下文提交行为测试使用。</summary>
    private sealed class CaptureLogger : ILoggerProvider, ILogger
    {
        public List<string> Warnings { get; } = [];

        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose() { }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter)
        {
            if (logLevel == LogLevel.Warning)
            {
                Warnings.Add(formatter(state, exception));
            }
        }
    }

    /// <summary>非主上下文显式设置 IsWritable=true 时，工作单元会保存其变更。</summary>
    [Fact]
    public async Task SaveChangesAsync_ExplicitWritableContextIsSaved()
    {
        var (provider, dispose) = CreateHost(CreateSettings(false, true), CreateSettings(true));
        try
        {
            using var scope = provider.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var contextA = scope.ServiceProvider.GetRequiredService<PrimaryContextA>();
            var contextB = scope.ServiceProvider.GetRequiredService<PrimaryContextB>();
            contextA.Entities.Add(new EntityA("a-saved"));
            contextB.Entities.Add(new EntityB("b-saved"));

            await unitOfWork.SaveChangesAsync();

            Assert.Equal(1, await contextA.Entities.CountAsync());
            Assert.Equal(1, await contextB.Entities.CountAsync());
        }
        finally
        {
            dispose();
        }
    }

    /// <summary>非主上下文有变更时告警且不保存，主上下文变更仍正常提交。</summary>
    [Fact]
    public async Task SaveChangesAsync_WarnsAboutNonPrimaryChangesWithoutSavingThem()
    {
        var logger = new CaptureLogger();
        var (provider, dispose) = CreateHost(CreateSettings(false), CreateSettings(true), logger);
        try
        {
            using var scope = provider.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var contextA = scope.ServiceProvider.GetRequiredService<PrimaryContextA>();
            var contextB = scope.ServiceProvider.GetRequiredService<PrimaryContextB>();
            contextA.Entities.Add(new EntityA("a-warning"));
            contextB.Entities.Add(new EntityB("b-saved"));

            await unitOfWork.SaveChangesAsync();

            Assert.Contains(nameof(PrimaryContextA), Assert.Single(logger.Warnings));
            Assert.Equal(EntityState.Added, contextA.ChangeTracker.Entries<EntityA>().Single().State);
            Assert.Equal(1, await contextB.Entities.CountAsync());
            Assert.Equal(0, await contextA.Entities.CountAsync());
        }
        finally
        {
            dispose();
        }
    }

    [Fact]
    public async Task SaveChangesAsync_IsPrimaryFlagDecidesCommitTargetAsync()
    {
        var (provider, dispose) = CreateHost(CreateSettings(false), CreateSettings(true));
        try
        {
            using var scope = provider.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            // 主上下文为 B（IsPrimary=true）：B 的新增实体应被 UoW 提交
            var contextB = scope.ServiceProvider.GetRequiredService<PrimaryContextB>();
            var addedEntityB = new EntityB("b-1");
            contextB.Set<EntityB>().Add(addedEntityB);
            await unitOfWork.SaveChangesAsync();

            // 上下文 A 的变更不参与提交（约定：非主上下文只读，变更随作用域丢弃）
            var contextA = scope.ServiceProvider.GetRequiredService<PrimaryContextA>();
            var addedEntityA = new EntityA("a-1");
            contextA.Set<EntityA>().Add(addedEntityA);
            await unitOfWork.SaveChangesAsync();

            Assert.Equal(EntityState.Unchanged, contextB.Entry(addedEntityB).State);
            Assert.Equal(EntityState.Added, contextA.Entry(addedEntityA).State);
        }
        finally
        {
            dispose();
        }
    }

    [Fact]
    public async Task SaveChangesAsync_MultiplePrimaryContexts_ThrowsInsteadOfAmbiguousCommitAsync()
    {
        var (provider, dispose) = CreateHost(CreateSettings(true), CreateSettings(true));
        try
        {
            using var scope = provider.CreateScope();
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();

            // 两个上下文同时标记为主上下文属配置矛盾：显式抛出，不得静默选其一
            var exception = await Assert.ThrowsAsync<MicroserviceFrameworkException>(
                () => unitOfWork.SaveChangesAsync());
            Assert.Contains("主（可写）上下文", exception.Message);
        }
        finally
        {
            dispose();
        }
    }
}
