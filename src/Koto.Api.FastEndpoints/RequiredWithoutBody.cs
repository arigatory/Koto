using System.Collections.Concurrent;
using System.Reflection;
using FastEndpoints;
using FluentValidation.Results;
using Koto.Domain;
using Microsoft.AspNetCore.Http;

namespace Koto.Api.FastEndpoints;

/// <summary>
/// Strict binding for a request without a JSON body (<c>GET /orders?status=new</c>, a route-only command): a
/// non-nullable property of the request the route and the query string leave out is answered with
/// <c>general.value.is-required</c> bound to the field, as a body would be. A nullable property, a parameter with a
/// default and a property with a FastEndpoints binding attribute stay optional; an <c>init</c> property of a value type
/// is not checked (its initializer may be the default).
/// </summary>
internal sealed class RequiredWithoutBody : IGlobalPreProcessor
{
    private static readonly ConcurrentDictionary<Type, Presence[]> Rules = new();

    private static readonly NullabilityInfoContext Nullability = new();

    public Task PreProcessAsync(IPreProcessorContext context, CancellationToken ct)
    {
        var request = context.HttpContext.Request;
        if (context.Request is not { } bound || context.HttpContext.ResponseStarted()
            || request.HasJsonContentType() || request.HasFormContentType)
        {
            return Task.CompletedTask;
        }

        List<ValidationFailure>? missing = null;
        foreach (var rule in Rules.GetOrAdd(bound.GetType(), RulesOf))
        {
            if (request.RouteValues.ContainsKey(rule.Name) || request.Query.ContainsKey(rule.Name))
                continue;
            if (rule.OnlyWhenNull && rule.Property.GetValue(bound) is not null)
                continue;
            (missing ??= []).Add(new ValidationFailure(rule.Name, "A value is required.") { CustomState = new Errors.General.ValueIsRequired() });
        }

        return missing is null ? Task.CompletedTask : context.HttpContext.Response.SendErrorsAsync(missing, cancellation: ct);
    }

    private static Presence[] RulesOf(Type type)
    {
        var parameters = type.GetConstructors().OrderByDescending(c => c.GetParameters().Length).FirstOrDefault()?.GetParameters()
            .Where(p => p.Name is not null)
            .ToDictionary(p => p.Name!, StringComparer.OrdinalIgnoreCase) ?? [];
        var rules = new List<Presence>();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (!property.CanWrite || property.Name == "EqualityContract" || KotoFastEndpointsConfig.HasBindingAttribute(type, property.Name))
                continue;
            var nullable = property.PropertyType.IsValueType
                ? Nullable.GetUnderlyingType(property.PropertyType) is not null
                : Nullability.Create(property).WriteState != NullabilityState.NotNull;
            if (nullable)
                continue;
            // [BindFrom("q")] names the property differently in the route and the query string.
            var name = property.GetCustomAttribute<BindFromAttribute>()?.Name ?? property.Name;
            if (parameters.TryGetValue(property.Name, out var parameter))
            {
                if (!parameter.HasDefaultValue)
                    rules.Add(new Presence(name, property, OnlyWhenNull: false));
            }
            else if (property.IsDefined(typeof(System.Runtime.CompilerServices.RequiredMemberAttribute)))
            {
                rules.Add(new Presence(name, property, OnlyWhenNull: false));
            }
            else if (!property.PropertyType.IsValueType)
            {
                rules.Add(new Presence(name, property, OnlyWhenNull: true));
            }
        }

        return [.. rules];
    }

    private sealed record Presence(string Name, PropertyInfo Property, bool OnlyWhenNull);
}
