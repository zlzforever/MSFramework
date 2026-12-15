using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MicroserviceFramework;
using MicroserviceFramework.Domain;
using MicroserviceFramework.Ef;
using MicroserviceFramework.Ef.Extensions;
using MicroserviceFramework.Ef.Repositories;
using MicroserviceFramework.Extensions.DependencyInjection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace MSFramework.Tests;

/// <summary>
/// 仓储按主键删除回归测试：
/// 验证按主键删除会递归加载聚合，客户端级联不依赖事先跟踪的子项数量。
/// 查询遵循全局查询过滤器：软删除行被隐藏视为不存在，不绕过租户隔离等其他过滤器。
/// </summary>
public class RepositoryDeletePointQueryTests
{
    /// <summary>
    /// 无审计接口的父聚合（物理删除），带集合导航
    /// </summary>
    public class Order : EntityBase<string>, IAggregateRoot<string>
    {
        public Order(string id) : base(id)
        {
        }

        /// <summary>
        /// 名称
        /// </summary>
        public string Name { get; set; }

        /// <summary>
        /// 子集合导航
        /// </summary>
        public List<Child> Children { get; set; } = [];
        public List<Child> History { get; set; } = [];
        public List<SoftOrder> RelatedOrders { get; set; } = [];
    }

    /// <summary>
    /// 子实体
    /// </summary>
    public class Child : EntityBase<int>
    {
        public Child(int id) : base(id)
        {
        }

        /// <summary>
        /// 父实体外键
        /// </summary>
        public string OrderId { get; set; }

        public List<Child> Descendants { get; set; } = [];

        /// <summary>
        /// 名称
        /// </summary>
        public string Name { get; set; }
    }

    /// <summary>
    /// 软删除父聚合（验证"已软删除则跳过"检查）
    /// </summary>
    public class SoftOrder : EntityBase<string>, IAggregateRoot<string>, IDeletion
    {
        public SoftOrder(string id) : base(id)
        {
        }

        public List<SoftChild> Children { get; set; } = [];

        /// <summary>
        /// 名称
        /// </summary>
        public string Name { get; set; }

        /// <inheritdoc/>
        public bool IsDeleted { get; private set; }

        /// <inheritdoc/>
        public string DeleterId { get; private set; }

        /// <inheritdoc/>
        public string DeleterName { get; private set; }

        /// <inheritdoc/>
        public DateTimeOffset? DeletionTime { get; private set; }

        /// <inheritdoc/>
        public void SetDeletion(string deleterId, string deleterName, DateTimeOffset? deletionTime = null)
        {
            IsDeleted = true;
            DeleterId = deleterId;
            DeleterName = deleterName;
            DeletionTime = deletionTime ?? DateTimeOffset.Now;
        }
    }

    public class SoftChild(int id) : DeletionEntity<int>(id)
    {
        public string OrderId { get; set; }
        public SoftOrder Order { get; set; }
        public List<Detail> Details { get; set; } = [];
    }

    public class Detail(int id) : DeletionEntity<int>(id)
    {
        public int ChildId { get; set; }
    }

    /// <summary>
    /// 测试用 DbContext
    /// </summary>
    public class DeleteTestContext(DbContextOptions<DeleteTestContext> options) : DbContextBase(options)
    {
        public DbSet<Order> Orders => Set<Order>();

        public DbSet<Child> Children => Set<Child>();

        public DbSet<SoftOrder> SoftOrders => Set<SoftOrder>();

        protected override void ApplyConfiguration(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>(builder =>
            {
                builder.Property(x => x.Id).HasMaxLength(36).IsRequired();
                builder.HasMany(x => x.Children).WithOne().HasForeignKey(x => x.OrderId)
                    .IsRequired().OnDelete(DeleteBehavior.ClientCascade);
                builder.HasMany(x => x.History).WithOne().HasForeignKey("HistoryOrderId");
                builder.Navigation(x => x.History).ExcludeFromAggregate();
                builder.HasMany(x => x.RelatedOrders).WithOne().HasForeignKey("RelatedOrderId");
            });
            modelBuilder.Entity<Child>().HasMany(x => x.Descendants).WithOne().HasForeignKey("ParentId");
            modelBuilder.Entity<Child>(builder => builder.Property(x => x.Id).IsRequired());
            modelBuilder.Entity<SoftOrder>(builder =>
            {
                builder.Property(x => x.Id).HasMaxLength(36).IsRequired();
                builder.HasMany(x => x.Children).WithOne(x => x.Order).HasForeignKey(x => x.OrderId).OnSoftDelete();
            });
            modelBuilder.Entity<SoftChild>().HasMany(x => x.Details).WithOne().HasForeignKey(x => x.ChildId).OnSoftDelete();
        }
    }

    /// <summary>
    /// 测试用实体配置查找器，将实体映射到测试 DbContext
    /// </summary>
    private sealed class TestEntityConfigurationTypeFinder(Type contextType) : IEntityConfigurationTypeFinder
    {
        public IEnumerable<IEntityTypeConfiguration> GetEntityTypeConfigurations(Type dbContextType) => [];

        public Type GetDbContextTypeForEntity(Type entityType) => contextType;

        public IEnumerable<Type> GetAllDbContextTypes() => [contextType];

        public bool HasDbContextForEntity<T>() => true;
    }

    /// <summary>
    /// 测试用作用域服务提供程序
    /// </summary>
    private sealed class TestScopeServiceProvider(IServiceProvider serviceProvider) : IScopeServiceProvider
    {
        public T GetService<T>() => serviceProvider.GetService<T>();
    }

    /// <summary>
    /// 测试宿主：持有 SQLite 内存连接与服务容器，保证连接在测试生命周期内存活
    /// </summary>
    private sealed class TestHost : IDisposable
    {
        public TestHost(ServiceProvider provider, SqliteConnection connection, Type initializerService)
        {
            Provider = provider;
            _connection = connection;
            _initializerService = initializerService;
        }

        public ServiceProvider Provider { get; }

        private readonly SqliteConnection _connection;
        private readonly Type _initializerService;

        // 仅执行当前宿主的初始化器，避免 UseMicroserviceFramework 覆写并行测试的全局 Defaults。
        public void Start()
        {
            foreach (var initializer in Provider.GetServices(_initializerService).OfType<InitializerBase>())
            {
                initializer.Start();
            }
        }

        public void Dispose()
        {
            _connection.Dispose();
            Provider.Dispose();
        }
    }

    /// <summary>
    /// 构建测试服务容器：注册 DbContext（SQLite 内存库）、设置、实体查找器、
    /// 作用域提供程序、DbContextFactory 与开放泛型仓储
    /// </summary>
    private static TestHost CreateHost(Action<IServiceCollection> configure = null)
    {
        // EnsureCreated 会生成外键；关闭 SQLite 外键检查，模拟框架迁移不创建物理外键的约定。
        var connection = new SqliteConnection("DataSource=:memory:;Foreign Keys=False");
        connection.Open();

        var services = new ServiceCollection();
        services.AddSingleton(new DbContextSettings { UseUnderScoreCase = true, DatabaseType = "Sqlite" });
        services.AddSingleton<IEntityConfigurationTypeFinder>(new TestEntityConfigurationTypeFinder(typeof(DeleteTestContext)));
        services.AddDbContext<DeleteTestContext>(options => options.UseSqlite(connection));
        services.AddEntityFrameworkExtension();
        configure?.Invoke(services);

        services.AddSingleton<IScopeServiceProvider>(provider => new TestScopeServiceProvider(provider));
        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<DeleteTestContext>().Database.EnsureCreated();

        var initializer = services.Single(x => typeof(InitializerBase).IsAssignableFrom(x.ImplementationType));
        return new TestHost(provider, connection, initializer.ServiceType);
    }

    [Fact]
    public void Find_StopsAtExcludedNavigationOtherRootAndCycle()
    {
        using var host = CreateHost();
        var context = host.Provider.GetRequiredService<DeleteTestContext>();
        context.Orders.Add(new Order("O1") { Children = [new Child(1)] });
        context.SaveChanges();
        context.ChangeTracker.Clear();

        var repository = new EfRepository<Order, string>(new DbContextFactory(host.Provider));
        var order = repository.Find("O1");
        var child = Assert.Single(order.Children);
        Assert.False(context.Entry(child).Collection(x => x.Descendants).IsLoaded);
        Assert.False(context.Entry(order).Collection(x => x.History).IsLoaded);
        Assert.False(context.Entry(order).Collection(x => x.RelatedOrders).IsLoaded);
    }

    [Fact]
    public async Task Delete_RejectsDetachedAndPartiallyLoadedAggregatesBeforeChangingState()
    {
        using var host = CreateHost();
        var context = host.Provider.GetRequiredService<DeleteTestContext>();
        var repository = new EfRepository<SoftOrder, string>(new DbContextFactory(host.Provider));
        var order = new SoftOrder("S1") { Children = [new SoftChild(1) { Details = [new Detail(10)] }] };
        context.Add(order);
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        Assert.Throws<InvalidOperationException>(() => repository.Delete(order));
        Assert.Empty(context.ChangeTracker.Entries());
        var partial = await context.SoftOrders.Include(x => x.Children).SingleAsync();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => repository.DeleteAsync(partial));
        Assert.Contains("Children.Details", error.Message);
        Assert.False(context.ChangeTracker.HasChanges());

        var complete = await repository.FindAsync("S1");
        Assert.Same(complete, Assert.Single(complete.Children).Order);
        Assert.Single(complete.Children[0].Details);
        repository.Delete(complete);
        Assert.Equal(EntityState.Deleted, context.Entry(complete).State);
    }

    private sealed class WarningLogger : ILogger, ILoggerProvider
    {
        public List<string> Messages { get; } = [];
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable BeginScope<TState>(TState state) => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;
        public void Dispose() { }
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception,
            Func<TState, Exception, string> formatter) => Messages.Add(formatter(state, exception));
    }

    [Fact]
    public void Startup_WarnsAboutBoundariesAndDepthWithoutTruncatingLoad()
    {
        var logger = new WarningLogger();
        using var host = CreateHost(services =>
        {
            services.AddLogging(builder => builder.AddProvider(logger));
            services.Configure<AggregateLoadOptions>(options => options.MaxDepth = 1);
        });
        host.Start();
        host.Start();
        Assert.Contains(logger.Messages, message => message.Contains("Children.Descendants"));
        Assert.Contains(logger.Messages, message => message.Contains("RelatedOrders"));
        Assert.Single(logger.Messages, message => message.Contains("深度 2/1") && message.Contains("Children.Details"));

        var context = host.Provider.GetRequiredService<DeleteTestContext>();
        context.Add(new SoftOrder("S1") { Children = [new SoftChild(1) { Details = [new Detail(10)] }] });
        context.SaveChanges();
        context.ChangeTracker.Clear();
        var repository = new EfRepository<SoftOrder, string>(new DbContextFactory(host.Provider));
        Assert.Single(Assert.Single(repository.Find("S1").Children).Details);
    }

    public class InvalidContext(DbContextOptions<InvalidContext> options) : DbContextBase(options)
    {
        protected override void ApplyConfiguration(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Order>().Ignore(x => x.History).Ignore(x => x.RelatedOrders);
            modelBuilder.Entity<Order>().HasMany(x => x.Children).WithOne().HasForeignKey(x => x.OrderId).OnSoftDelete();
        }
    }

    [Fact]
    public void Startup_RejectsOnSoftDeleteWithoutDeletionInterface()
    {
        using var host = CreateHost(services =>
        {
            services.AddSingleton<IEntityConfigurationTypeFinder>(new TestEntityConfigurationTypeFinder(typeof(InvalidContext)));
            services.AddDbContext<InvalidContext>(options => options.UseSqlite("DataSource=:memory:"));
        });
        var error = Assert.Throws<InvalidOperationException>(host.Start);
        Assert.Contains("OnSoftDelete", error.Message);
        Assert.Contains("IDeletion", error.Message);
    }

    /// <summary>
    /// 异步按主键删除：空跟踪器下也能级联物理删除。
    /// </summary>
    [Fact]
    public async Task DeleteAsync_ById_LoadsAndDeletesChildren()
    {
        using var host = CreateHost();
        using var seedContext = host.Provider.GetRequiredService<DeleteTestContext>();
        seedContext.Orders.Add(new Order("O1")
        {
            Name = "order",
            Children = [new Child(1) { Name = "c1" }, new Child(2) { Name = "c2" }]
        });
        await seedContext.SaveChangesAsync();

        // 新作用域上下文：空 ChangeTracker，模拟独立请求（仓储与上下文须取自同一作用域）
        using var scope = host.Provider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<DeleteTestContext>();
        var repository = new EfRepository<Order, string>(new DbContextFactory(scope.ServiceProvider));

        // Act：按主键删除
        await repository.DeleteAsync("O1");

        Assert.Equal(2, context.ChangeTracker.Entries<Child>().Count());

        await context.SaveChangesAsync();

        Assert.False(await context.Orders.IgnoreQueryFilters().AnyAsync(x => x.Id == "O1"));
        Assert.False(await context.Children.AnyAsync());
    }

    /// <summary>
    /// 同步按主键删除：与异步版一致。
    /// </summary>
    [Fact]
    public void Delete_ById_LoadsAndDeletesChildren()
    {
        using var host = CreateHost();
        using var seedContext = host.Provider.GetRequiredService<DeleteTestContext>();
        seedContext.Orders.Add(new Order("O1")
        {
            Name = "order",
            Children = [new Child(1) { Name = "c1" }, new Child(2) { Name = "c2" }]
        });
        seedContext.SaveChanges();

        using var scope = host.Provider.CreateScope();
        using var context = scope.ServiceProvider.GetRequiredService<DeleteTestContext>();
        var repository = new EfRepository<Order, string>(new DbContextFactory(scope.ServiceProvider));

        // Act
        repository.Delete("O1");

        Assert.Equal(2, context.ChangeTracker.Entries<Child>().Count());

        context.SaveChanges();
        Assert.False(context.Orders.IgnoreQueryFilters().Any(x => x.Id == "O1"));
        Assert.False(context.Children.Any());
        repository.Delete("O1");
    }

    /// <summary>
    /// 同一上下文中预先加载聚合后，按主键删除会级联物理删除已跟踪的子项。
    /// </summary>
    [Fact]
    public void Delete_ById_WithLoadedChildren_ClientCascadesPhysicalDelete()
    {
        using var host = CreateHost();
        var context = host.Provider.GetRequiredService<DeleteTestContext>();
        var repository = host.Provider.GetRequiredService<IRepository<Order, string>>();
        context.Orders.Add(new Order("O1")
        {
            Name = "order",
            Children = [new Child(1) { Name = "c1" }, new Child(2) { Name = "c2" }]
        });
        context.SaveChanges();
        context.ChangeTracker.Clear();
        Assert.Equal(2, repository.Find("O1").Children.Count);

        repository.Delete("O1");
        context.SaveChanges();

        Assert.False(context.Orders.Any());
        Assert.False(context.Children.Any());
    }

    /// <summary>
    /// OnSoftDelete 逐层软删除所有可见子项，保存后仍保留各级外键。
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task DeleteAsync_ById_SoftDeletesEntireAggregate(int trackedCount)
    {
        using var host = CreateHost();
        var context = host.Provider.GetRequiredService<DeleteTestContext>();
        var repository = host.Provider.GetRequiredService<IRepository<SoftOrder, string>>();
        context.SoftOrders.Add(new SoftOrder("S1")
        {
            Name = "soft",
            Children = [new SoftChild(1) { Details = [new Detail(10)] }, new SoftChild(2)]
        });
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();
        var children = context.Set<SoftChild>();
        await children.Where(x => x.Id <= trackedCount).LoadAsync();

        await repository.DeleteAsync("S1");
        Assert.Equal(2, context.ChangeTracker.Entries<SoftChild>().Count());
        await context.SaveChangesAsync();
        context.ChangeTracker.Clear();

        Assert.False(await context.SoftOrders.AnyAsync());
        Assert.True((await context.SoftOrders.IgnoreQueryFilters().SingleAsync()).IsDeleted);
        Assert.False(await children.AnyAsync());
        var detail = await context.Set<Detail>().IgnoreQueryFilters().SingleAsync();
        Assert.True(detail.IsDeleted);
        Assert.Equal(1, detail.ChildId);
        var rows = await children.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, child =>
        {
            Assert.Equal("S1", child.OrderId);
            Assert.True(child.IsDeleted);
        });
    }

    /// <summary>
    /// 按主键删除软删除实体：第一次删除转为软删除（行保留），再次删除时全局过滤器
    /// 已隐藏该行、视为不存在而跳过，不重复软删。
    /// </summary>
    [Fact]
    public async Task DeleteAsync_SoftDeletedEntity_SoftDeletesOnceAndSkipsOnRepeat()
    {
        using var host = CreateHost();
        using var context = host.Provider.GetRequiredService<DeleteTestContext>();
        var repository = new EfRepository<SoftOrder, string>(new DbContextFactory(host.Provider));

        // Arrange：新增（插入 IsDeleted=false，插入不自动软删除）
        var order = new SoftOrder("S1") { Name = "soft" };
        repository.Add(order);
        await context.SaveChangesAsync();
        Assert.False(order.IsDeleted);

        // Act：第一次按主键删除 → 软删除
        await repository.DeleteAsync("S1");
        await context.SaveChangesAsync();

        // Assert：转为软删除而非物理删除，行仍存在
        Assert.True(order.IsDeleted);
        Assert.Equal(1, await context.SoftOrders.IgnoreQueryFilters().CountAsync(x => x.Id == "S1"));

        // Act：再次按主键删除 → 已软删除，跳过
        await repository.DeleteAsync("S1");
        await context.SaveChangesAsync();

        // Assert：仍只有一条，未产生物理删除
        Assert.Equal(1, await context.SoftOrders.IgnoreQueryFilters().CountAsync(x => x.Id == "S1"));
    }
}
