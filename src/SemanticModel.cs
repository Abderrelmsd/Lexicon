namespace Lexicon;

/// <summary>Collects a module's part of the model.</summary>
public sealed class ModelBuilder
{
    internal List<Entity> Entities { get; } = [];
    internal List<Attribute> Attributes { get; } = [];
    internal List<Relationship> Relationships { get; } = [];
    internal List<Metric> Metrics { get; } = [];
    internal List<ExampleQuestion> Examples { get; } = [];

    public string Module { get; }

    public ModelBuilder(string module) => Module = module;

    public ModelBuilder Entity(Entity entity) { Entities.Add(entity with { Module = Module }); return this; }
    public ModelBuilder Attribute(Attribute attribute) { Attributes.Add(attribute); return this; }
    public ModelBuilder Relationship(Relationship relationship) { Relationships.Add(relationship); return this; }
    public ModelBuilder Metric(Metric metric) { Metrics.Add(metric); return this; }
    public ModelBuilder Example(string culture, string question, SemanticQuery query) { Examples.Add(new ExampleQuestion(Module, culture, question, query)); return this; }
}

/// <summary>A module's contribution, registered with <c>AddLexiconModel</c>.</summary>
public sealed record ModelContribution(string Module, Action<ModelBuilder> Build);

/// <summary>The whole model: every module's entities, attributes, relationships, metrics and examples, validated once.</summary>
public sealed class SemanticModel
{
    public IReadOnlyDictionary<string, Entity> Entities { get; }
    public IReadOnlyDictionary<string, Attribute> Attributes { get; }
    public IReadOnlyList<Relationship> Relationships { get; }
    public IReadOnlyDictionary<string, Metric> Metrics { get; }
    public IReadOnlyList<ExampleQuestion> Examples { get; }
    public ModelOptions Options { get; }

    public SemanticModel(IEnumerable<ModelContribution> contributions, ModelOptions? options = null)
    {
        Options = options ?? new ModelOptions();
        var entities = new Dictionary<string, Entity>(StringComparer.Ordinal);
        var attributes = new Dictionary<string, Attribute>(StringComparer.Ordinal);
        var metrics = new Dictionary<string, Metric>(StringComparer.Ordinal);
        var relationships = new List<Relationship>();
        var examples = new List<ExampleQuestion>();
        var errors = new List<string>();

        var builders = contributions.Select(c => { var b = new ModelBuilder(c.Module); c.Build(b); return b; }).ToList();
        foreach (var e in builders.SelectMany(b => b.Entities))
            if (!entities.TryAdd(e.Name, e)) errors.Add($"Entity '{e.Name}' is defined twice.");
        foreach (var a in builders.SelectMany(b => b.Attributes))
        {
            if (!entities.ContainsKey(a.Entity)) errors.Add($"Attribute '{a.Id}' names an unknown entity.");
            else if (!attributes.TryAdd(a.Id, a)) errors.Add($"Attribute '{a.Id}' is defined twice.");
        }

        foreach (var r in builders.SelectMany(b => b.Relationships))
        {
            if (!entities.ContainsKey(r.From) || !entities.ContainsKey(r.To)) errors.Add($"Relationship '{r.Name}' names an unknown entity.");
            else if (relationships.Any(x => x.From == r.From && x.Name == r.Name)) errors.Add($"Relationship '{r.From}.{r.Name}' is defined twice.");
            else relationships.Add(r);
        }

        foreach (var m in builders.SelectMany(b => b.Metrics))
        {
            if (!entities.ContainsKey(m.Entity)) { errors.Add($"Metric '{m.Name}' names an unknown entity."); continue; }
            if (!metrics.TryAdd(m.Name, m)) errors.Add($"Metric '{m.Name}' is defined twice.");
            if (m.TimeAttribute is not null && (!attributes.TryGetValue(m.Entity + "." + m.TimeAttribute, out var time) || time.Type != ValueType.Date))
                errors.Add($"Metric '{m.Name}': its time attribute must be a date on '{m.Entity}'.");
            foreach (var f in m.Filters)
                if (!attributes.ContainsKey(m.Entity + "." + f.Attribute)) errors.Add($"Metric '{m.Name}' filters on an unknown attribute '{f.Attribute}'.");
        }

        foreach (var m in metrics.Values)
            foreach (var alt in m.Alternatives)
                if (!metrics.ContainsKey(alt)) errors.Add($"Metric '{m.Name}' names an unknown alternative '{alt}'.");

        examples.AddRange(builders.SelectMany(b => b.Examples));
        if (errors.Count > 0) throw new InvalidOperationException("The semantic model is invalid:" + Environment.NewLine + string.Join(Environment.NewLine, errors));

        Entities = entities;
        Attributes = attributes;
        Relationships = relationships;
        Metrics = metrics;
        Examples = examples;
    }
}

/// <summary>Attributes a tenant adds at runtime (custom fields), on top of the modules' model.</summary>
public interface ITenantModelSource
{
    ValueTask<IReadOnlyList<Attribute>> AttributesAsync(Guid tenant, CancellationToken cancellationToken = default);
}

/// <summary>Keeps tenant attributes in memory; a product registers them when a custom field is defined.</summary>
public sealed class InMemoryTenantModelSource : ITenantModelSource
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, IReadOnlyList<Attribute>> _byTenant = new();

    public void Set(Guid tenant, IEnumerable<Attribute> attributes) => _byTenant[tenant] = attributes.Select(a => a with { Tenant = tenant }).ToList();

    public ValueTask<IReadOnlyList<Attribute>> AttributesAsync(Guid tenant, CancellationToken cancellationToken = default) =>
        ValueTask.FromResult(_byTenant.TryGetValue(tenant, out var list) ? list : (IReadOnlyList<Attribute>)[]);
}
