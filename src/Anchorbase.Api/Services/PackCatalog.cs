using Anchorbase.Api.Domain;
using Anchorbase.Api.Infrastructure;
using Anchorbase.Api.Security;

namespace Anchorbase.Api.Services;

/// <summary>
/// A domain pack: an industry's collections, plus the agent roles that suit them. Installing one
/// gives a project a working data model for that industry in one call.
/// </summary>
public sealed record DomainPack(
    string Name,
    string Title,
    string Description,
    IReadOnlyList<PackCollection> Collections,
    IReadOnlyList<PackRole> Roles,
    IReadOnlyList<PackGold>? Gold = null);

/// <summary>A gold table the pack defines over its tables: a ready-made report.</summary>
public sealed record PackGold(string Name, string? Description, Gold.GoldDefinition Definition);

public sealed record PackCollection(string Name, string? Description, IReadOnlyList<FieldDef> Fields);

/// <summary>A ready-made set of grants for an agent working in this domain.</summary>
public sealed record PackRole(string Name, string Description, IReadOnlyList<Grant> Grants);

public sealed class PackCatalog(IReadOnlyList<DomainPack> packs)
{
    public IReadOnlyList<DomainPack> All { get; } = packs;

    public DomainPack? Find(string name) => All.FirstOrDefault(p => p.Name == name);

    /// <summary>Looks up "pack/role", for example "billing/billing-assistant".</summary>
    public PackRole? FindRole(string qualified)
    {
        var parts = qualified.Split('/', 2);
        return parts.Length == 2 ? Find(parts[0])?.Roles.FirstOrDefault(r => r.Name == parts[1]) : null;
    }

    /// <summary>Loads the packs embedded in this assembly from Packs/*.json.</summary>
    public static PackCatalog LoadEmbedded()
    {
        var assembly = typeof(PackCatalog).Assembly;
        var packs = new List<DomainPack>();
        foreach (var resource in assembly.GetManifestResourceNames().Where(n => n.EndsWith(".json", StringComparison.Ordinal)))
        {
            using var stream = assembly.GetManifestResourceStream(resource)!;
            using var reader = new StreamReader(stream);
            var pack = Json.Read<DomainPack>(reader.ReadToEnd());

            foreach (var c in pack.Collections)
            {
                var errors = SchemaValidator.ValidateDefinition(c.Fields);
                if (errors.Count > 0)
                    throw new InvalidOperationException($"Pack {pack.Name}, collection {c.Name}: {string.Join(" ", errors)}");
            }

            packs.Add(pack);
        }

        return new PackCatalog(packs);
    }
}
