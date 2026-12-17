using MicroserviceFramework.Extensions.DependencyInjection;
using MongoDB.Bson;
using Template.Domain.Aggregates;

namespace Template.Domain.Queries;

/// <summary>商品只读查询契约。参数和结果使用领域类型，具体查询技术由 Infrastructure 提供。</summary>
public interface IProductQueries : IScopeDependency
{
    /// <summary>读取未删除商品。</summary>
    Task<Product?> GetAsync(ObjectId id, CancellationToken cancellationToken = default);

    /// <summary>按名称关键词统计未删除商品。</summary>
    Task<int> CountAsync(string keyword, CancellationToken cancellationToken = default);

    /// <summary>按稳定排序读取一页未删除商品。</summary>
    Task<IReadOnlyList<Product>> ListAsync(string keyword, int skip, int take,
        CancellationToken cancellationToken = default);
}
