using Koto.Application;
using Shop.Domain.Orders;

namespace Shop.Application.Orders;

public interface IOrderRepository : IRepository<Order, OrderId>;
