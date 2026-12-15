using MicroserviceFramework.Common;
using MicroserviceFramework.Ef;
using MicroserviceFramework.Ef.Extensions;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Ordering.Domain.AggregateRoots.Order;

namespace Ordering.Infrastructure.EntityConfigurations;

public class OrderConfiguration : EntityTypeConfigurationBase<Order, OrderingContext>
{
    public override void Configure(EntityTypeBuilder<Order> builder)
    {
        // builder.Property(x => x.Id).HasMaxLength(36);
        builder.OwnsOne(o => o.Address, x =>
        {
            x.Property(y => y.City).HasMaxLength(200).IsRequired();
            x.Property(y => y.Country).HasMaxLength(50).IsRequired();
            x.Property(y => y.ZipCode).HasMaxLength(20).IsRequired();
            x.Property(y => y.State).HasMaxLength(200).IsRequired();
            x.Property(y => y.Street).HasMaxLength(200).IsRequired();
        });
        // 测试 Object  会自动设置长度
        builder.Property(x => x.TestId);
        builder.Property(x => x.Description).HasMaxLength(2000).IsRequired(false);

        // 购买人是下单时的历史快照，属于订单聚合；不配置到 UserInfo 的导航。
        builder.OwnsOne(o => o.Buyer, buyer =>
        {
            // 历史数据可能没有快照，因此列保持可空；新订单由 BuyerSnapshot.Create 保证 Id 非空。
            buyer.Property(x => x.Id).HasMaxLength(36);
            buyer.Property(x => x.Name).HasMaxLength(255);
        });
        // 测试枚举是否正常
        builder.Property(x => x.Status).HasMaxLength(20).IsRequired();
        builder.Property(x => x.List).UseJson(typeof(HashSet<string>), JsonDataType.JSON);
        builder.Property(x => x.Dict).UseJson(JsonDataType.JSON);
        builder.Property(x => x.Extra).UseJson(JsonDataType.JSON);
        builder.HasMany(x => x.Items).WithOne(x => x.Order).OnSoftDelete();

        // builder.HasMany(x => x.Items)
        //     .WithOne(x => x.Order)
        //     .HasForeignKey("OrderId")
        //     .IsRequired()
        //     // 由聚合移除子项时交给 EF 标记 Deleted，再由框架转换为软删除；数据库 FK 不做级联。
        //     .OnDelete(DeleteBehavior.ClientCascade);

        // var navigation = builder.Metadata.FindNavigation(nameof(Order.Items));
        //
        // // DDD Patterns comment:
        // //Set as field (New since EF 1.1) to access the OrderItem collection property through its field
        // navigation?.SetPropertyAccessMode(PropertyAccessMode.Field);

        // builder.ConfigureCreation();
        builder.HasIndex(x => x.CreationTime);
    }
}
