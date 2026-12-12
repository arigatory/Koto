using Koto.Domain;

namespace EventRules.Neighbour;

/// <summary>A type of another bounded context EventRules only refers to.</summary>
public sealed record Rack(Guid Id);

/// <summary>Not a domain of EventRules: its events are not checked there.</summary>
public sealed record RackMoved(Guid Rack) : DomainEvent;
