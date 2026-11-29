using System.Text.Json.Serialization;
using Koto.Application;
using Koto.Domain;
using Microsoft.Extensions.Logging;

namespace LeakyDomain.Domain;

/// <summary>Everything a domain type should not do: serialization attributes, a unit of work, a logger.</summary>
public sealed class Customer : AggregateRoot<Guid>
{
    [JsonPropertyName("name")]
    public string Name { get; private set; } = "";

    public async Task RenameAsync(string name, IUnitOfWork unitOfWork, ILogger logger)
    {
        Name = name;
        logger.LogInformation("Renamed");
        await unitOfWork.CommitAsync().ConfigureAwait(false);
    }
}
