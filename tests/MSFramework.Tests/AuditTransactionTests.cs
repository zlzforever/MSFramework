using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MicroserviceFramework.Auditing;
using MicroserviceFramework.Auditing.Model;
using MicroserviceFramework.Domain;
using MicroserviceFramework.Ef;
using MicroserviceFramework.Ef.Extensions;
using MicroserviceFramework.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace MSFramework.Tests;

/// <summary>
/// 验证事务型审计存储在业务 SaveChanges 内落库，而不是提交后由外部存储再次写入。
/// </summary>
public class AuditTransactionTests
{
    /// <summary>测试实体。</summary>
    public class AuditOrder : CreationAggregateRoot<string>
    {
        /// <summary>创建测试订单。</summary>
        public AuditOrder(string id, string name) : base(id) => Name = name;

        /// <summary>名称。</summary>
        public string Name { get; set; }

        /// <summary>需要从审计快照隐藏的业务凭据。</summary>
        [AuditRedact]
        public string Secret { get; set; }
    }

    /// <summary>映射审计实体的测试上下文。</summary>
    public class AuditContext(DbContextOptions<AuditContext> options) : DbContextBase(options)
    {
        /// <inheritdoc />
        protected override void ApplyConfiguration(ModelBuilder modelBuilder)
        {
            modelBuilder.ApplyAuditingConfiguration();
            modelBuilder.Entity<AuditOrder>(builder =>
                builder.Property(x => x.Id).HasMaxLength(36).IsRequired());
        }
    }

    /// <summary>不映射审计模型的上下文，用于验证配置错误。</summary>
    public class MissingAuditContext(DbContextOptions<MissingAuditContext> options) : DbContextBase(options)
    {
        /// <inheritdoc />
        protected override void ApplyConfiguration(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<AuditOrder>(builder =>
                builder.Property(x => x.Id).HasMaxLength(36).IsRequired());
        }
    }

    private sealed class Finder : IEntityConfigurationTypeFinder
    {
        private static readonly Dictionary<Type, Type> Map = new()
        {
            [typeof(AuditOrder)] = typeof(AuditContext)
        };

        public IEnumerable<IEntityTypeConfiguration> GetEntityTypeConfigurations(Type dbContextType) => [];
        public Type GetDbContextTypeForEntity(Type entityType) => Map.GetValueOrDefault(entityType);
        public IEnumerable<Type> GetAllDbContextTypes() => Map.Values.Distinct();
        public bool HasDbContextForEntity<T>() => Map.ContainsKey(typeof(T));
    }

    private sealed class ScopeProvider(IServiceProvider provider) : IScopeServiceProvider
    {
        public T GetService<T>() => provider.GetService<T>();
    }

    /// <summary>审计明细必须归属上级，删除已加载的审计操作应逐层删除明细。</summary>
    [Fact]
    public async Task AuditOperation_RequiresParentsAndCascadesToTrackedDetails()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddSingleton(new DbContextSettings { DatabaseType = "Sqlite" });
        services.AddSingleton<IEntityConfigurationTypeFinder, Finder>();
        services.AddDbContext<AuditContext>(options => options.UseSqlite(connection));
        services.AddSingleton<IScopeServiceProvider>(provider => new ScopeProvider(provider));
        using var provider = services.BuildServiceProvider();
        using var context = provider.GetRequiredService<AuditContext>();
        await context.Database.EnsureCreatedAsync();

        foreach (var type in new[] { typeof(AuditEntity), typeof(AuditProperty) })
        {
            var fk = Assert.Single(context.Model.FindEntityType(type)!.GetForeignKeys());
            Assert.True(fk.IsRequired);
            Assert.Equal(DeleteBehavior.ClientCascade, fk.DeleteBehavior);
        }

        var operation = AuditOperation.CreateForLocalEvent("test", "trace");
        var entity = new AuditEntity(nameof(AuditOrder), "order-1", OperationType.Add);
        entity.AddProperties([new AuditProperty("Name", "string", null, "first")]);
        operation.AddEntities([entity]);
        context.Add(operation);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        var saved = await context.Set<AuditOperation>().Include(x => x.Entities).ThenInclude(x => x.Properties).SingleAsync();
        var detail = Assert.Single(saved.Entities);
        Assert.Equal("order-1", detail.EntityId);
        Assert.Single(detail.Properties);
        context.Remove(saved);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        Assert.False(await context.Set<AuditOperation>().AnyAsync());
        Assert.False(await context.Set<AuditEntity>().AnyAsync());
        Assert.False(await context.Set<AuditProperty>().AnyAsync());
    }

    /// <summary>验证业务值保留，而新增和修改审计的敏感值被遮蔽。</summary>
    [Fact]
    public async Task SaveChanges_RedactsSnapshotsAndPreservesBusinessValues()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddSingleton(new DbContextSettings { DatabaseType = "Sqlite" });
        services.AddSingleton<IEntityConfigurationTypeFinder, Finder>();
        services.AddDbContext<AuditContext>(options => options.UseSqlite(connection));
        var root = services.BuildServiceProvider();
        services.AddSingleton<IScopeServiceProvider>(new ScopeProvider(root));
        using var provider = services.BuildServiceProvider();
        using var context = provider.GetRequiredService<AuditContext>();
        await context.Database.EnsureCreatedAsync();
        var operation = AuditOperation.CreateForLocalEvent("test", "trace");
        AuditOperationContext.Value = operation;
        try
        {
            var order = new AuditOrder("1", "first") { Secret = "original-secret" };
            context.Add(order);
            await context.SaveChangesAsync();
            order.Secret = "replacement-secret";
            await context.SaveChangesAsync();
            context.ChangeTracker.Clear();
            Assert.Equal("replacement-secret", (await context.Set<AuditOrder>().SingleAsync()).Secret);
            var properties = await context.Set<AuditProperty>().Where(x => x.Name == "Secret").ToListAsync();
            Assert.Equal(2, properties.Count);
            Assert.All(properties, property => Assert.Equal("[REDACTED]", property.NewValue));
            Assert.Contains(properties, property => property.OriginalValue == "[REDACTED]");
        }
        finally
        {
            AuditOperationContext.Value = null;
            root.Dispose();
        }
    }

    /// <summary>验证显式事务回滚时业务和审计记录均不保留。</summary>
    [Fact]
    public async Task SaveChanges_ExplicitRollback_RemovesBusinessAndAudit()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddSingleton(new DbContextSettings { DatabaseType = "Sqlite" });
        services.AddSingleton<IEntityConfigurationTypeFinder, Finder>();
        services.AddDbContext<AuditContext>(options => options.UseSqlite(connection));
        using var root = services.BuildServiceProvider();
        services.AddSingleton<IScopeServiceProvider>(new ScopeProvider(root));
        using var provider = services.BuildServiceProvider();
        using var context = provider.GetRequiredService<AuditContext>();
        await context.Database.EnsureCreatedAsync();
        await using var transaction = await context.Database.BeginTransactionAsync();
        AuditOperationContext.Value = AuditOperation.CreateForLocalEvent("test", "trace");
        try
        {
            context.Add(new AuditOrder("rollback", "order"));
            await context.SaveChangesAsync();
            await transaction.RollbackAsync();
            context.ChangeTracker.Clear();
            Assert.Empty(await context.Set<AuditOrder>().ToListAsync());
            Assert.Empty(await context.Set<AuditOperation>().ToListAsync());
        }
        finally
        {
            AuditOperationContext.Value = null;
        }
    }

    /// <summary>审计表写入失败时，业务变更也必须回滚。</summary>
    [Fact]
    public async Task SaveChanges_AuditInsertFailure_RollsBackBusiness()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        connection.Open();
        var services = new ServiceCollection();
        services.AddSingleton(new DbContextSettings { DatabaseType = "Sqlite" });
        services.AddSingleton<IEntityConfigurationTypeFinder, Finder>();
        services.AddDbContext<AuditContext>(options => options.UseSqlite(connection));
        using var root = services.BuildServiceProvider();
        services.AddSingleton<IScopeServiceProvider>(new ScopeProvider(root));
        using var provider = services.BuildServiceProvider();
        using var context = provider.GetRequiredService<AuditContext>();
        await context.Database.EnsureCreatedAsync();
        var table = context.Model.FindEntityType(typeof(AuditOperation))!.GetTableName();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE TRIGGER FailAudit BEFORE INSERT ON \"{table}\" BEGIN SELECT RAISE(ABORT, 'audit failed'); END;";
        await command.ExecuteNonQueryAsync();
        AuditOperationContext.Value = AuditOperation.CreateForLocalEvent("test", "trace");
        try
        {
            context.Add(new AuditOrder("failure", "order"));
            await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
            context.ChangeTracker.Clear();
            Assert.Empty(await context.Set<AuditOrder>().ToListAsync());
            Assert.Empty(await context.Set<AuditOperation>().ToListAsync());
        }
        finally
        {
            AuditOperationContext.Value = null;
        }
    }

    /// <summary>审计模型缺失时必须拒绝保存业务变更。</summary>
    [Fact]
    public async Task SaveChanges_MissingAuditModel_RejectsBusinessChanges()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddSingleton(new DbContextSettings { DatabaseType = "Sqlite" });
        services.AddSingleton<IEntityConfigurationTypeFinder, Finder>();
        services.AddDbContext<MissingAuditContext>(options => options.UseSqlite(connection));
        using var root = services.BuildServiceProvider();
        services.AddSingleton<IScopeServiceProvider>(new ScopeProvider(root));
        using var provider = services.BuildServiceProvider();
        using var context = provider.GetRequiredService<MissingAuditContext>();
        await context.Database.EnsureCreatedAsync();
        AuditOperationContext.Value = AuditOperation.CreateForLocalEvent("test", "trace");
        try
        {
            context.Add(new AuditOrder("missing-model", "order"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            Assert.Empty(await context.Set<AuditOrder>().AsNoTracking().ToListAsync());
        }
        finally
        {
            AuditOperationContext.Value = null;
        }
    }

    /// <summary>审计目标上下文不匹配时不得提交业务变更。</summary>
    [Fact]
    public async Task SaveChanges_WrongAuditContext_RejectsBusinessChanges()
    {
        using var connection = new SqliteConnection("DataSource=:memory:");
        await connection.OpenAsync();
        var services = new ServiceCollection();
        services.AddSingleton(new DbContextSettings { DatabaseType = "Sqlite" });
        services.AddSingleton<IEntityConfigurationTypeFinder, Finder>();
        services.AddDbContext<AuditContext>(options => options.UseSqlite(connection));
        using var root = services.BuildServiceProvider();
        services.AddSingleton<IScopeServiceProvider>(new ScopeProvider(root));
        using var provider = services.BuildServiceProvider();
        using var context = provider.GetRequiredService<AuditContext>();
        await context.Database.EnsureCreatedAsync();
        AuditOperationContext.Value = AuditOperation.CreateForLocalEvent("test", "trace");
        AuditOperationContext.ContextType = typeof(MissingAuditContext);
        try
        {
            context.Add(new AuditOrder("wrong-context", "order"));
            await Assert.ThrowsAsync<InvalidOperationException>(() => context.SaveChangesAsync());
            Assert.Empty(await context.Set<AuditOrder>().AsNoTracking().ToListAsync());
            Assert.Empty(await context.Set<AuditOperation>().AsNoTracking().ToListAsync());
        }
        finally
        {
            AuditOperationContext.Value = null;
            AuditOperationContext.ContextType = null;
        }
    }

}
