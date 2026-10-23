namespace Lexicon;

public enum FilterOperator { Equals, NotEquals, In, NotIn, GreaterThan, GreaterOrEqual, LessThan, LessOrEqual, Between, Contains, IsNull, IsNotNull }

/// <summary>Grain for grouping a date or instant.</summary>
public enum TimeGrain { Day, Week, Month, Quarter, Year, FiscalQuarter, FiscalYear }

/// <summary>A grouping: an attribute (<c>customer.country</c>, or just <c>status</c> on the metric's entity), and a grain for dates.</summary>
public sealed record DimensionRef(string Attribute, TimeGrain? Grain = null);

public sealed record Filter(string Attribute, FilterOperator Operator, IReadOnlyList<object?> Values)
{
    public static Filter Is(string attribute, object? value) => new(attribute, FilterOperator.Equals, [value]);
}

public sealed record OrderBy(string Field, bool Descending = false);

/// <summary>Inclusive range of business dates applied to the metrics' time attribute.</summary>
public sealed record DateRange(DateOnly From, DateOnly To);

/// <summary>
/// The structured query: what Sage produces from a question and what Reports and the public API send. It names model elements only;
/// it never carries SQL.
/// </summary>
public sealed record SemanticQuery
{
    public IReadOnlyList<string> Metrics { get; init; } = [];
    public IReadOnlyList<DimensionRef> Dimensions { get; init; } = [];
    public IReadOnlyList<Filter> Filters { get; init; } = [];
    public DateRange? Period { get; init; }
    public IReadOnlyList<OrderBy> OrderBy { get; init; } = [];
    public int? Limit { get; init; }

    /// <summary>Attributes to list row by row when there are no metrics (a list of overdue invoices).</summary>
    public IReadOnlyList<string> Fields { get; init; } = [];
}

/// <summary>Who asks, and over which companies.</summary>
public sealed record QueryContext(Guid Tenant, IReadOnlyList<Guid> Companies, IReadOnlySet<string> Permissions)
{
    /// <summary>Each company's base currency; money metrics need them to agree.</summary>
    public IReadOnlyDictionary<Guid, string> BaseCurrencies { get; init; } = new Dictionary<Guid, string>();

    /// <summary>First month of the fiscal year (1 = January), for fiscal grains.</summary>
    public int FiscalYearStartMonth { get; init; } = 1;

    /// <summary>The companies' IANA time zone: instants are grouped by the day they fall on there.</summary>
    public string TimeZone { get; init; } = "UTC";
}

public sealed record QueryError(string Field, string Code, string Message);

/// <summary>The query was refused; nothing ran.</summary>
public sealed class SemanticQueryException(IReadOnlyList<QueryError> errors)
    : Exception("The query was refused: " + string.Join("; ", errors.Select(e => e.Message)))
{
    public IReadOnlyList<QueryError> Errors { get; } = errors;
}

public sealed record ResultColumn(string Name, ValueType Type, string Label, string? Currency = null, string? Format = null);

/// <summary>Parameterised SQL (Npgsql's <c>@p0</c> style) meant for the read replica, plus the shape of its result.</summary>
public sealed record CompiledQuery(string Sql, IReadOnlyDictionary<string, object?> Parameters, IReadOnlyList<ResultColumn> Columns, string? Currency);
