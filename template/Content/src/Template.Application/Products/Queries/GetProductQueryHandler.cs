using MicroserviceFramework.Mediator;
using Template.Domain.Queries;

namespace Template.Application.Products.Queries;

/// <summary>通过领域查询契约读取商品并映射为 Application DTO。</summary>
public class GetProductQueryHandler(IProductQueries queries)
    : IRequestHandler<GetProductQuery, ProductOut?>
{
    /// <inheritdoc />
    public async Task<ProductOut?> HandleAsync(GetProductQuery request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var product = await queries.GetAsync(request.Id, cancellationToken);
        return product is null ? null : ProductOut.From(product);
    }
}
