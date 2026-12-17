using Microsoft.EntityFrameworkCore;
using MongoDB.Bson;
using Template.Domain.Aggregates;
using Template.Domain.Queries;

namespace Template.Infrastructure.Queries;

/// <summary>商品查询的 EF 实现。查询使用无跟踪实体，Application 负责映射为输出 DTO。</summary>
public class ProductQueries(TemplateDbContext context) : IProductQueries
{
    /// <inheritdoc />
    public Task<Product?> GetAsync(ObjectId id, CancellationToken cancellationToken = default) =>
        Query(string.Empty).FirstOrDefaultAsync(product => product.Id == id, cancellationToken);

    /// <inheritdoc />
    public Task<int> CountAsync(string keyword, CancellationToken cancellationToken = default) =>
        Query(keyword).CountAsync(cancellationToken);

    /// <inheritdoc />
    public async Task<IReadOnlyList<Product>> ListAsync(string keyword, int skip, int take,
        CancellationToken cancellationToken = default) =>
        await Query(keyword)
            .OrderByDescending(product => product.CreationTime)
            .ThenBy(product => product.Id)
            .Skip(skip).Take(take)
            .ToListAsync(cancellationToken);

    private IQueryable<Product> Query(string keyword)
    {
        var products = context.Set<Product>().AsNoTracking();
        keyword = keyword.Trim();
        return string.IsNullOrEmpty(keyword)
            ? products
            : products.Where(product => product.Name.Contains(keyword));
    }
}
