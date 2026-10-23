namespace Lexicon;

/// <summary>An element of the model a user may query, in their language: what Sage retrieves and the public API documents.</summary>
public sealed record CatalogEntry(
    string Kind,
    string Name,
    string Entity,
    string Label,
    IReadOnlyList<string> Synonyms,
    string? Description,
    string? Type,
    IReadOnlyList<string> Values,
    IReadOnlyList<string> Alternatives);

/// <summary>The part of the model a user may see.</summary>
public interface ISemanticCatalog
{
    ValueTask<IReadOnlyList<CatalogEntry>> DescribeAsync(QueryContext context, string culture, CancellationToken cancellationToken = default);

    /// <summary>The example questions in a culture (falling back to English), for retrieval and the evaluation set.</summary>
    IReadOnlyList<ExampleQuestion> Examples(string culture);
}

internal sealed class SemanticCatalog(SemanticModel model, ITenantModelSource tenantModel) : ISemanticCatalog
{
    public async ValueTask<IReadOnlyList<CatalogEntry>> DescribeAsync(QueryContext context, string culture, CancellationToken cancellationToken = default)
    {
        bool Allowed(string? p) => p is null || context.Permissions.Contains(p);
        IReadOnlyList<string> Synonyms(Wording w) =>
            w.Synonyms is null ? [] : w.Synonyms.TryGetValue(culture, out var s) ? s : w.Synonyms.TryGetValue(culture.Split('-')[0], out s) ? s : [];

        var entries = new List<CatalogEntry>();
        foreach (var m in model.Metrics.Values.OrderBy(m => m.Name, StringComparer.Ordinal))
        {
            if (!Allowed(m.Permission) || !Allowed(model.Entities[m.Entity].Permission)) continue;
            entries.Add(new CatalogEntry("metric", m.Name, m.Entity, m.Wording.Label(culture), Synonyms(m.Wording), m.Description, m.Money ? "money" : "number", [], m.Alternatives));
        }

        var attributes = model.Attributes.Values.Concat((await tenantModel.AttributesAsync(context.Tenant, cancellationToken)).Where(a => model.Entities.ContainsKey(a.Entity)));
        foreach (var a in attributes.OrderBy(a => a.Entity, StringComparer.Ordinal).ThenBy(a => a.Name, StringComparer.Ordinal))
        {
            if (!Allowed(a.Permission) || !Allowed(model.Entities[a.Entity].Permission)) continue;
            if (a.PersonalData && !Allowed(model.Options.PersonalDataPermission)) continue;
            entries.Add(new CatalogEntry(a.Groupable ? "dimension" : "attribute", a.Name, a.Entity, a.Wording.Label(culture), Synonyms(a.Wording), a.Description, a.Type.ToString().ToLowerInvariant(), a.Values ?? [], []));
        }

        return entries;
    }

    public IReadOnlyList<ExampleQuestion> Examples(string culture)
    {
        var language = culture.Split('-')[0];
        var own = model.Examples.Where(e => e.Culture == culture || e.Culture == language).ToList();
        return own.Count > 0 ? own : model.Examples.Where(e => e.Culture == "en").ToList();
    }
}
