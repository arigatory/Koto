using System.Linq.Expressions;
using System.Reflection;
using Koto.Domain;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Koto.Infrastructure.EFCore.ValueConverters;

/// <summary>
/// EF Core <see cref="ValueConverter"/> for <see cref="StronglyTypedId{T}"/> subclasses. Reading calls the id's
/// constructor that takes the raw value directly (an expression EF compiles into its materializer), with no
/// reflection per value.
/// </summary>
public sealed class StronglyTypedIdValueConverter<TId, TRaw> : ValueConverter<TId, TRaw>
    where TId : StronglyTypedId<TRaw>
    where TRaw : notnull, IComparable<TRaw>
{
    private static readonly Expression<Func<TRaw, TId>> FromRaw = BuildFromRaw();

    /// <summary>Initializes a new converter.</summary>
    /// <exception cref="InvalidOperationException"><typeparamref name="TId"/> has no constructor that takes a <typeparamref name="TRaw"/>.</exception>
    public StronglyTypedIdValueConverter()
        : base(id => id.Value, FromRaw)
    {
    }

    private static Expression<Func<TRaw, TId>> BuildFromRaw()
    {
        var constructor = typeof(TId).GetConstructor(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, [typeof(TRaw)])
            ?? throw new InvalidOperationException(
                $"{typeof(TId).Name} needs a constructor that takes the raw value ({typeof(TRaw).Name}), " +
                $"e.g. 'public sealed record {typeof(TId).Name}({typeof(TRaw).Name} Value) : StronglyTypedId<{typeof(TRaw).Name}>(Value);'.");
        var raw = Expression.Parameter(typeof(TRaw), "raw");
        return Expression.Lambda<Func<TRaw, TId>>(Expression.New(constructor, raw), raw);
    }
}
