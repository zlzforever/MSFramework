using MicroserviceFramework.Mediator;
using MongoDB.Bson;

namespace Template.Application.Products.Queries;

/// <summary>按标识读取商品。</summary>
public record GetProductQuery(ObjectId Id) : Request<ProductOut?>;
