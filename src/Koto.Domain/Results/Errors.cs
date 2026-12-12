namespace Koto.Domain;

/// <summary>
/// Shared error catalog, organized by area. Create entries with <c>new</c>: <c>new Errors.General.ValueIsRequired()</c>.
/// "Not found" has no general entry: declare a typed one where the entity lives — <c>record OrderNotFound(Guid OrderId)</c>.
/// </summary>
public static class Errors
{
    /// <summary>General-purpose errors applicable across all domains.</summary>
    public static class General
    {
        /// <summary>A required value was not provided.</summary>
        public sealed record ValueIsRequired()
            : Error("general.value.is-required", "A value is required.");

        /// <summary>A value's length is outside the allowed range.</summary>
        /// <param name="Min">Minimum allowed length.</param>
        /// <param name="Max">Maximum allowed length.</param>
        public sealed record InvalidLength(int Min, int Max)
            : Error("general.value.invalid-length", $"Length must be between {Min} and {Max}.");

        /// <summary>A collection contains fewer items than required.</summary>
        /// <param name="Min">Minimum number of items.</param>
        /// <param name="Actual">Actual number of items.</param>
        public sealed record CollectionIsTooSmall(int Min, int Actual)
            : Error("general.collection.too-small", $"Collection must have at least {Min} items, but has {Actual}.");

        /// <summary>A collection contains more items than allowed.</summary>
        /// <param name="Max">Maximum number of items.</param>
        /// <param name="Actual">Actual number of items.</param>
        public sealed record CollectionIsTooLarge(int Max, int Actual)
            : Error("general.collection.too-large", $"Collection must have at most {Max} items, but has {Actual}.");
    }
}
