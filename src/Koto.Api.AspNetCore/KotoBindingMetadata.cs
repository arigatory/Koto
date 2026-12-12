using System.ComponentModel;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;

namespace Koto.Api.AspNetCore;

/// <summary>
/// Strict binding for MVC values outside the body: a parameter of a non-nullable value type without a default
/// (<c>[FromQuery] int page</c>, a constructor parameter of a record read from the query string) must be in the
/// request, as in Minimal APIs and FastEndpoints. MVC would bind <c>0</c>; with <c>IsBindingRequired</c> the missing
/// value lands in the model state, and <see cref="KotoModelState"/> answers it with <c>general.value.is-required</c>.
/// A non-nullable reference type needs nothing here: MVC already treats it as required.
/// </summary>
internal sealed class KotoBindingMetadata : IBindingMetadataProvider
{
    public void CreateBindingMetadata(BindingMetadataProviderContext context)
    {
        var parameter = context.Key.ParameterInfo;
        var type = context.Key.ModelType;
        if (parameter is null || !type.IsValueType || Nullable.GetUnderlyingType(type) is not null
            || parameter.HasDefaultValue || parameter.IsOptional)
        {
            return;
        }

        // A value a route, query string or header can spell (int, Guid, an enum), not a CancellationToken.
        if (TypeDescriptor.GetConverter(type).CanConvertFrom(typeof(string)))
            context.BindingMetadata.IsBindingRequired = true;
    }
}
