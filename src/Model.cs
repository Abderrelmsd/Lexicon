namespace Lexicon;

/// <summary>Kind of value an attribute holds; it decides which filters and grains apply.</summary>
public enum ValueType { Text, Number, Money, Date, Instant, Boolean, Identifier }

/// <summary>How a metric aggregates.</summary>
public enum Aggregation { Sum, Count, CountDistinct, Average, Min, Max }

public enum Cardinality { ManyToOne, OneToMany, OneToOne }

/// <summary>
/// A SQL fragment for a column or expression. A plain identifier (<c>total</c>) is quoted and qualified; anything else is an
/// expression written by the model's author in which <c>{t}</c> stands for the entity's table alias
/// (<c>{t}.custom_fields->>'region'</c>). Expressions never contain user input: values always go in parameters.
/// </summary>
public readonly record struct Sql(string Text)
{
    public static implicit operator Sql(string text) => new(text);

    internal bool IsIdentifier => Text.Length > 0 && (char.IsLetter(Text[0]) || Text[0] == '_') && Text.All(c => char.IsLetterOrDigit(c) || c == '_');

    internal string Render(string alias) => IsIdentifier ? $"{alias}.\"{Text}\"" : Text.Replace("{t}", alias, StringComparison.Ordinal);
}

/// <summary>Labels and synonyms per culture, for people and for Sage's retrieval.</summary>
public sealed record Wording(IReadOnlyDictionary<string, string> Labels, IReadOnlyDictionary<string, IReadOnlyList<string>>? Synonyms = null)
{
    public static Wording Of(string english, string? estonian = null) =>
        new(estonian is null ? new Dictionary<string, string> { ["en"] = english } : new Dictionary<string, string> { ["en"] = english, ["et"] = estonian });

    public string Label(string culture) =>
        Labels.TryGetValue(culture, out var l) ? l
        : Labels.TryGetValue(culture.Split('-')[0], out l) ? l
        : Labels.TryGetValue("en", out l) ? l
        : Labels.Values.FirstOrDefault() ?? "";
}

/// <summary>A table or view the model reads, with its tenant (always) and company (when scoped) columns.</summary>
public sealed record Entity(string Name, string Source, Wording Wording)
{
    public string Key { get; init; } = "id";
    public string TenantColumn { get; init; } = "tenant_id";

    /// <summary>The company column; null for organization-wide entities (customers shared by every company).</summary>
    public string? CompanyColumn { get; init; } = "company_id";

    public string? Description { get; init; }

    /// <summary>Permission needed to read anything from this entity; null when none beyond the attributes' and metrics'.</summary>
    public string? Permission { get; init; }

    public string Module { get; init; } = "";
}

public sealed record Attribute(string Entity, string Name, Sql Expression, ValueType Type, Wording Wording)
{
    public string? Description { get; init; }

    /// <summary>Personal data (a person's name, e-mail, address): reading it needs <see cref="ModelOptions.PersonalDataPermission"/>.</summary>
    public bool PersonalData { get; init; }

    public string? Permission { get; init; }

    /// <summary>Whether a query may group by it (a dimension). Amounts and free text usually are not.</summary>
    public bool Groupable { get; init; } = true;

    /// <summary>Allowed values, for Sage and for validating equality filters (statuses).</summary>
    public IReadOnlyList<string>? Values { get; init; }

    /// <summary>Set for attributes registered at runtime for one tenant (custom fields).</summary>
    public Guid? Tenant { get; init; }

    internal string Id => Entity + "." + Name;
}

/// <summary>A link from one entity to another: <c>From.FromColumn = To.ToColumn</c> (and equal tenants).</summary>
public sealed record Relationship(string Name, string From, string FromColumn, string To, Cardinality Cardinality)
{
    public string ToColumn { get; init; } = "id";
}

/// <summary>A fixed filter in a metric's definition (paid invoices only).</summary>
public sealed record MetricFilter(string Attribute, FilterOperator Operator, IReadOnlyList<object> Values);

public sealed record Metric(string Name, string Entity, Aggregation Aggregation, Sql Expression, Wording Wording)
{
    public string? Description { get; init; }
    public IReadOnlyList<MetricFilter> Filters { get; init; } = [];

    /// <summary>The attribute a query's time range and time grains apply to (an issue date, a posting date).</summary>
    public string? TimeAttribute { get; init; }

    /// <summary>
    /// Money metrics sum an amount already converted to the company's base currency at the document's rate (the rate is stored on
    /// the document). Their result is in the base currency, so a query over companies with different base currencies is refused.
    /// </summary>
    public bool Money { get; init; }

    public string? Unit { get; init; }
    public string? Format { get; init; }

    /// <summary>Names of metrics a user may have meant instead (net vs gross revenue), for Sage's clarifying questions.</summary>
    public IReadOnlyList<string> Alternatives { get; init; } = [];

    public string? Permission { get; init; }
}

/// <summary>A canonical question and the query that answers it; also the evaluation set.</summary>
public sealed record ExampleQuestion(string Module, string Culture, string Question, SemanticQuery Query);

/// <summary>Model-wide settings.</summary>
public sealed class ModelOptions
{
    public string PersonalDataPermission { get; set; } = "personal_data.read";

    /// <summary>Largest row count a query may return.</summary>
    public int MaxLimit { get; set; } = 10_000;

    /// <summary>Most groupings in one query.</summary>
    public int MaxDimensions { get; set; } = 5;
}
