using MicroserviceFramework.Common;
using MicroserviceFramework.Mediator;
using Template.Domain.Queries;

namespace Template.Application.Products.Queries;

/// <summary>通过领域层查询契约读取商品，Application 负责分页参数和 DTO 映射。</summary>
public class PagedProductQueryHandler(IProductQueries queries)
    : IRequestHandler<PagedProductQuery, PaginationResult<ProductOut>>
{
    /// <inheritdoc />
    public async Task<PaginationResult<ProductOut>> HandleAsync(PagedProductQuery request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var keyword = request.Keyword?.Trim() ?? string.Empty;
        var skip = checked((request.Page - 1) * request.Limit);
        var total = await queries.CountAsync(keyword, cancellationToken);
        var products = await queries.ListAsync(keyword, skip, request.Limit, cancellationToken);
        return new PaginationResult<ProductOut>(request.Page, request.Limit, total,
            products.Select(ProductOut.From).ToArray());
    }
}
