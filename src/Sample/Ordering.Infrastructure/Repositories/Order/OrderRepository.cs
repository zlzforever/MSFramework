using MicroserviceFramework.Ef;

namespace Ordering.Infrastructure.Repositories.Order;

public partial class OrderRepository
{
    public OrderRepository(DbContextFactory dbContextFactory) : base(dbContextFactory)
    {
        UseQuerySplittingBehavior = true;
    }

    public void B()
    {
        // this.Add(null);
        // var a = Store.First();
    }
}
