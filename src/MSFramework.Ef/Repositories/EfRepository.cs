using System;
using System.Linq;
using System.Linq.Expressions;
using System.Threading;
using System.Threading.Tasks;
using MicroserviceFramework.Domain;
using Microsoft.EntityFrameworkCore;

namespace MicroserviceFramework.Ef.Repositories;

/// <summary>
/// 无键 EF Core 仓储基类，面向复合主键（多属性作主键、无 Id 包装）的聚合根。
/// <para>
/// 为兑现非泛型 <see cref="IAggregateRoot"/> 接口「主键可能不是 Id 或为复合主键」的设计初衷而提供：
/// 聚合根以多个标量属性直接作为主键（无 Id 包装）时，无法使用 <see cref="EfRepository{TEntity,TKey}"/>，
/// 应继承本基类并通过表达式谓词（<see cref="FindAsync(System.Linq.Expressions.Expression{Func{TAggregateRoot,bool}},System.Threading.CancellationToken)"/>）
/// 完成查询。<see cref="EfRepository{TEntity,TKey}"/> 继承自本类，复用 Store/查询/审计逻辑。
/// </para>
/// </summary>
/// <typeparam name="TAggregateRoot">聚合根类型，需实现非泛型 <see cref="IAggregateRoot"/></typeparam>
public class EfRepository<TAggregateRoot> : IRepository<TAggregateRoot>, IEfRepository
    where TAggregateRoot : class, IAggregateRoot
{
    /// <summary>
    /// 当前 DbContext 实例，供派生仓储按主键点查等内部操作使用
    /// </summary>
    protected DbContextBase DBContext { get; }

    /// <summary>
    ///
    /// </summary>
    protected DbSet<TAggregateRoot> DbSet { get; }

    /// <summary>
    /// 获取可查询的实体集合，默认递归加载聚合内导航
    /// </summary>
    // ReSharper disable once VirtualMemberNeverOverridden.Global
    protected virtual IQueryable<TAggregateRoot> Store
        => field ??= BuildQueryable(DbSet);

    /// <summary>
    /// 获取或设置是否启用查询拆分行为
    /// </summary>
    public bool? UseQuerySplittingBehavior { get; init; }

    /// <summary>
    /// 初始化 EfRepository 实例
    /// </summary>
    /// <param name="dbContextFactory">数据库上下文工厂</param>
    public EfRepository(DbContextFactory dbContextFactory)
    {
        DBContext = dbContextFactory.GetDbContext<TAggregateRoot>();
        DbSet = DBContext.Set<TAggregateRoot>();
    }

    /// <summary>
    /// 沿聚合内的主端到从端导航递归加载，保留全局查询过滤器。
    /// </summary>
    /// <param name="dbSet">实体集合</param>
    /// <returns>包含聚合导航与查询拆分策略的查询</returns>
    protected virtual IQueryable<TAggregateRoot> BuildQueryable(DbSet<TAggregateRoot> dbSet)
    {
        IQueryable<TAggregateRoot> queryable = dbSet;

        foreach (var path in AggregateLoadPlan.For(dbSet.EntityType).IncludePaths)
        {
            queryable = queryable.Include(path);
        }

        var useSplitQuery = UseQuerySplittingBehavior ?? true;
        return useSplitQuery
            ? queryable.AsSplitQuery()
            : queryable.AsSingleQuery();
    }

    /// <summary>
    /// 通过表达式谓词查找聚合根。
    /// 复合主键实体无单一 TKey，须通过成员等值谓词（如 <c>x =&gt; x.OrderId == orderId &amp;&amp; x.ProductId == productId</c>）定位；
    /// 对实现 <see cref="IDeletion"/> 的实体，已软删除的记录视为不存在（返回 null），与既有全局查询过滤器行为保持一致。
    /// </summary>
    /// <param name="predicate">查询谓词，用于定位聚合根</param>
    /// <param name="cancellationToken">取消令牌</param>
    /// <returns>匹配的聚合根，未找到或已软删除则返回 null</returns>
    public virtual Task<TAggregateRoot> FindAsync(
        Expression<Func<TAggregateRoot, bool>> predicate,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return Store.FirstOrDefaultAsync(predicate, cancellationToken);
    }

    /// <summary>
    /// 通过表达式谓词同步查找聚合根。
    /// 复合主键实体无单一 TKey，须通过成员等值谓词（如 <c>x =&gt; x.OrderId == orderId &amp;&amp; x.ProductId == productId</c>）定位；
    /// 对实现 <see cref="IDeletion"/> 的实体，已软删除的记录视为不存在（返回 null），与既有全局查询过滤器行为保持一致。
    /// </summary>
    /// <param name="predicate">查询谓词，用于定位聚合根</param>
    /// <returns>匹配的聚合根，未找到或已软删除则返回 null</returns>
    /// <exception cref="ArgumentNullException">predicate 为 null 时抛出</exception>
    public virtual TAggregateRoot Find(
        Expression<Func<TAggregateRoot, bool>> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        return Store.FirstOrDefault(predicate);
    }

    /// <summary>
    /// 添加新实体到仓储
    /// </summary>
    /// <param name="entity">要添加的实体</param>
    public virtual void Add(TAggregateRoot entity)
    {
        DbSet.Add(entity);
    }

    /// <summary>
    /// 异步添加新实体到仓储
    /// </summary>
    /// <param name="entity">要添加的实体</param>
    /// <param name="cancellationToken">取消令牌</param>
    public virtual async Task AddAsync(TAggregateRoot entity,
        CancellationToken cancellationToken = default)
    {
        await DbSet.AddAsync(entity, cancellationToken);
    }

    /// <summary>
    /// 从仓储中删除实体。包含聚合内导航时必须先加载并跟踪完整聚合。
    /// </summary>
    /// <param name="entity">要删除的实体</param>
    public virtual void Delete(TAggregateRoot entity)
    {
        ArgumentNullException.ThrowIfNull(entity);
        AggregateLoadPlan.For(DbSet.EntityType).EnsureLoaded(DBContext, entity);
        DbSet.Remove(entity);
    }

    /// <summary>
    /// 异步从仓储中删除实体
    /// </summary>
    /// <param name="entity">要删除的实体</param>
    /// <param name="cancellationToken"></param>
    /// <returns>异步任务</returns>
    public virtual Task DeleteAsync(TAggregateRoot entity,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Delete(entity);
        return Task.CompletedTask;
    }
}

/// <summary>
/// EF Core 仓储基类，提供聚合根的增删改查基础实现
/// </summary>
/// <typeparam name="TEntity">聚合根实体类型</typeparam>
/// <typeparam name="TKey">实体主键类型</typeparam>
public class EfRepository<TEntity, TKey> : EfRepository<TEntity>, IRepository<TEntity, TKey>
    where TEntity : class, IAggregateRoot<TKey> where TKey : IEquatable<TKey>
{
    /// <summary>
    /// 初始化 EfRepository 实例
    /// </summary>
    /// <param name="dbContextFactory">数据库上下文工厂</param>
    public EfRepository(DbContextFactory dbContextFactory) : base(dbContextFactory)
    {
    }

    /// <summary>
    /// 根据主键查找实体。
    /// 经 <c>Store</c>（默认递归加载聚合）以主键等值谓词查询，仅支持单键语义；
    /// 对实现 <see cref="IDeletion"/> 的实体，已软删除的记录视为不存在（返回 null），与既有全局查询过滤器行为保持一致。
    /// </summary>
    /// <param name="id">实体主键（标量键，如 string/int/long/ObjectId/Guid）；传 null 时返回 null 不抛异常</param>
    /// <returns>匹配的实体，未找到或已软删除则返回 null</returns>
    public virtual TEntity Find(TKey id)
    {
        return id is null
            ? null
            : Find(x => x.Id.Equals(id));
    }

    /// <summary>
    /// 异步根据主键查找实体。
    /// 经 <c>Store</c>（默认递归加载聚合）以主键等值谓词查询，仅支持单键语义；
    /// 对实现 <see cref="IDeletion"/> 的实体，已软删除的记录视为不存在（返回 null），与既有全局查询过滤器行为保持一致。
    /// </summary>
    /// <param name="id">实体主键（标量键，如 string/int/long/ObjectId/Guid）；传 null 时返回 null 不抛异常</param>
    /// <param name="cancellationToken"></param>
    /// <returns>匹配的实体，未找到或已软删除则返回 null</returns>
    public virtual Task<TEntity> FindAsync(TKey id,
        CancellationToken cancellationToken = default)
    {
        return id is null
            ? Task.FromResult<TEntity>(null)
            : FindAsync(x => x.Id.Equals(id), cancellationToken);
    }

    /// <summary>
    /// 根据主键删除实体。
    /// 通过 Find 加载聚合以支持客户端级联；不存在或已软删除时跳过。
    /// </summary>
    /// <param name="id">要删除的实体主键；传 null 时静默返回</param>
    public virtual void Delete(TKey id)
    {
        if (id == null)
        {
            return;
        }

        var entity = Find(id);
        if (entity is not null and not IDeletion { IsDeleted: true })
        {
            Delete(entity);
        }
    }

    /// <summary>
    /// 异步根据主键删除实体。
    /// 通过 FindAsync 加载聚合以支持客户端级联；不存在或已软删除时跳过。
    /// </summary>
    /// <param name="id">要删除的实体主键；传 null 时静默返回</param>
    /// <param name="cancellationToken"></param>
    /// <returns>表示异步操作的任务</returns>
    public virtual async Task DeleteAsync(TKey id,
        CancellationToken cancellationToken = default)
    {
        if (id == null)
        {
            return;
        }

        var entity = await FindAsync(id, cancellationToken);
        if (entity is not null and not IDeletion { IsDeleted: true })
        {
            await DeleteAsync(entity, cancellationToken);
        }
    }
}
