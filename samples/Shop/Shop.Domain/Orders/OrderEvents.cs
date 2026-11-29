using Koto.Domain;
using Shop.Domain.Customers;

namespace Shop.Domain.Orders;

// What happened to an order. Domain events stay inside the service.

public sealed record OrderPlacedDomainEvent(OrderId OrderId, CustomerId CustomerId) : DomainEvent;

public sealed record OrderCancelledDomainEvent(OrderId OrderId, string Reason) : DomainEvent;
