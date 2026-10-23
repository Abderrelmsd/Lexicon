using System.Globalization;
using System.Text;

namespace Lexicon;

/// <summary>Validates a structured query against the model and the asker's permissions, and compiles it to SQL.</summary>
public interface ISemanticCompiler
{
    /// <summary>The SQL, or <see cref="SemanticQueryException"/> listing everything wrong with the query.</summary>
    ValueTask<CompiledQuery> CompileAsync(SemanticQuery query, QueryContext context, CancellationToken cancellationToken = default);

    /// <summary>The problems with a query, without compiling it (empty when it would compile).</summary>
    ValueTask<IReadOnlyList<QueryError>> ValidateAsync(SemanticQuery query, QueryContext context, CancellationToken cancellationToken = default);
}

internal sealed class SemanticCompiler(SemanticModel model, ITenantModelSource tenantModel) : ISemanticCompiler
{
    public async ValueTask<CompiledQuery> CompileAsync(SemanticQuery query, QueryContext context, CancellationToken cancellationToken = default)
    {
        var compilation = new Compilation(model, await tenantModel.AttributesAsync(context.Tenant, cancellationToken), query, context);
        var result = compilation.Run();
        if (compilation.Errors.Count > 0) throw new SemanticQueryException(compilation.Errors);
        return result!;
    }

    public async ValueTask<IReadOnlyList<QueryError>> ValidateAsync(SemanticQuery query, QueryContext context, CancellationToken cancellationToken = default)
    {
        var compilation = new Compilation(model, await tenantModel.AttributesAsync(context.Tenant, cancellationToken), query, context);
        compilation.Run();
        return compilation.Errors;
    }
}

internal sealed class Compilation
{
    private readonly SemanticModel _model;
    private readonly Dictionary<string, Attribute> _attributes;
    private readonly SemanticQuery _query;
    private readonly QueryContext _context;
    private readonly Dictionary<string, object?> _parameters = new(StringComparer.Ordinal);
    private readonly List<Join> _joins = [];
    private Entity _base = null!;

    public List<QueryError> Errors { get; } = [];

    private sealed record Join(string Path, Entity Entity, string Alias, string On);

    public Compilation(SemanticModel model, IReadOnlyList<Attribute> tenantAttributes, SemanticQuery query, QueryContext context)
    {
        _model = model;
        _query = query;
        _context = context;
        _attributes = new Dictionary<string, Attribute>(model.Attributes, StringComparer.Ordinal);
        foreach (var a in tenantAttributes)
        {
            // A custom field never shadows a model attribute, and only extends entities the model knows.
            if (model.Entities.ContainsKey(a.Entity)) _attributes.TryAdd(a.Id, a with { Tenant = context.Tenant });
        }
    }

    public CompiledQuery? Run()
    {
        if (_context.Companies.Count == 0) Error("companies", "no_company", "The query names no company.");
        if (_query.Metrics.Count == 0 && _query.Fields.Count == 0) Error("metrics", "empty", "Ask for at least one metric or field.");
        if (_query.Metrics.Count > 0 && _query.Fields.Count > 0) Error("fields", "mixed", "A query either aggregates metrics or lists fields, not both.");
        if (_query.Dimensions.Count > _model.Options.MaxDimensions) Error("dimensions", "too_many", $"At most {_model.Options.MaxDimensions} groupings.");
        var limit = _query.Limit ?? _model.Options.MaxLimit;
        if (limit < 1 || limit > _model.Options.MaxLimit) Error("limit", "out_of_range", $"The limit must be between 1 and {_model.Options.MaxLimit}.");
        if (_context.FiscalYearStartMonth is < 1 or > 12) Error("fiscalYearStartMonth", "out_of_range", "The fiscal year starts in a month from 1 to 12.");
        if (Errors.Count > 0) return null;

        // The metrics' entity, or the first field's, is the base everything joins from.
        var metrics = new List<Metric>();
        foreach (var name in _query.Metrics)
        {
            if (!_model.Metrics.TryGetValue(name, out var metric)) { Error("metrics", "unknown_metric", $"There is no metric '{name}'."); continue; }
            if (!Allowed(metric.Permission)) { Error("metrics", "forbidden", $"Metric '{name}' needs a permission the user lacks."); continue; }
            metrics.Add(metric);
        }

        var baseName = metrics.FirstOrDefault()?.Entity ?? _query.Fields.Select(f => f.Split('.')[0]).FirstOrDefault(n => _model.Entities.ContainsKey(n));
        if (baseName is null) { if (Errors.Count == 0) Error("fields", "unknown_attribute", "Fields are named entity.attribute."); return null; }
        if (metrics.Select(m => m.Entity).Distinct().Count() > 1) Error("metrics", "different_entities", "Metrics on different entities are asked in separate queries.");
        _base = _model.Entities[baseName];
        if (!Allowed(_base.Permission)) Error("metrics", "forbidden", $"Reading '{_base.Name}' needs a permission the user lacks.");

        string? currency = null;
        if (metrics.Any(m => m.Money))
        {
            var currencies = _context.Companies.Select(c => _context.BaseCurrencies.GetValueOrDefault(c)).Distinct().ToList();
            if (currencies.Count != 1 || currencies[0] is null) Error("companies", "mixed_currencies", "Money metrics need companies with one base currency; ask per company.");
            else currency = currencies[0];
        }

        var select = new List<string>();
        var columns = new List<ResultColumn>();
        var groupBy = new List<int>();
        var outputNames = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var (dimension, i) in _query.Dimensions.Select((d, i) => (d, i)))
        {
            var resolved = Resolve(dimension.Attribute, $"dimensions[{i}]");
            if (resolved is null) continue;
            var (attribute, alias) = resolved.Value;
            if (!attribute.Groupable) { Error($"dimensions[{i}]", "not_groupable", $"'{dimension.Attribute}' cannot be grouped by."); continue; }
            var expression = attribute.Expression.Render(alias);
            if (dimension.Grain is { } grain)
            {
                if (attribute.Type is not (ValueType.Date or ValueType.Instant)) { Error($"dimensions[{i}]", "grain_on_non_date", $"'{dimension.Attribute}' is not a date."); continue; }
                expression = Grain(expression, attribute.Type, grain);
            }

            var name = dimension.Grain is { } g ? $"{dimension.Attribute}:{g.ToString().ToLowerInvariant()}" : dimension.Attribute;
            outputNames[name] = select.Count;
            groupBy.Add(select.Count + 1);
            select.Add($"{expression} AS {Quote(name)}");
            columns.Add(new ResultColumn(name, dimension.Grain is null ? attribute.Type : ValueType.Date, attribute.Wording.Label("en")));
        }

        foreach (var metric in metrics)
        {
            var conditions = new List<string>();
            foreach (var f in metric.Filters)
            {
                var attribute = _attributes[metric.Entity + "." + f.Attribute];
                var condition = Condition(attribute, attribute.Expression.Render("t0"), f.Operator, f.Values.Cast<object?>().ToList(), $"metric '{metric.Name}'");
                if (condition is not null) conditions.Add(condition);
            }

            if (_query.Period is { } period)
            {
                if (metric.TimeAttribute is null) Error("period", "no_time_attribute", $"Metric '{metric.Name}' has no date to apply a period to.");
                else if (period.From > period.To) Error("period", "inverted", "The period ends before it starts.");
                else
                {
                    var time = _attributes[metric.Entity + "." + metric.TimeAttribute].Expression.Render("t0");
                    conditions.Add($"{time} BETWEEN {Parameter(period.From)} AND {Parameter(period.To)}");
                }
            }

            outputNames[metric.Name] = select.Count;
            select.Add($"{Aggregate(metric, metric.Expression.Render("t0"), conditions)} AS {Quote(metric.Name)}");
            columns.Add(new ResultColumn(metric.Name, metric.Money ? ValueType.Money : ValueType.Number, metric.Wording.Label("en"), metric.Money ? currency : null, metric.Format));
        }

        foreach (var (field, i) in _query.Fields.Select((f, i) => (f, i)))
        {
            var resolved = Resolve(field, $"fields[{i}]");
            if (resolved is null) continue;
            var (attribute, alias) = resolved.Value;
            outputNames[field] = select.Count;
            select.Add($"{attribute.Expression.Render(alias)} AS {Quote(field)}");
            columns.Add(new ResultColumn(field, attribute.Type, attribute.Wording.Label("en")));
        }

        var where = new List<string>
        {
            $"t0.{Quote(_base.TenantColumn)} = @tenant",
        };
        if (_base.CompanyColumn is not null) where.Add($"t0.{Quote(_base.CompanyColumn)} = ANY(@companies)");
        foreach (var (filter, i) in _query.Filters.Select((f, i) => (f, i)))
        {
            var resolved = Resolve(filter.Attribute, $"filters[{i}]");
            if (resolved is null) continue;
            var (attribute, alias) = resolved.Value;
            var condition = Condition(attribute, attribute.Expression.Render(alias), filter.Operator, filter.Values, $"filters[{i}]");
            if (condition is not null) where.Add(condition);
        }

        var order = new List<string>();
        foreach (var (o, i) in _query.OrderBy.Select((o, i) => (o, i)))
        {
            if (!outputNames.TryGetValue(o.Field, out var position)) { Error($"orderBy[{i}]", "unknown_field", $"'{o.Field}' is not in the result."); continue; }
            order.Add($"{position + 1}{(o.Descending ? " DESC" : "")}");
        }

        if (order.Count == 0) order.AddRange(groupBy.Select(p => p.ToString(CultureInfo.InvariantCulture)));
        if (Errors.Count > 0) return null;

        _parameters["tenant"] = _context.Tenant;
        _parameters["companies"] = _context.Companies.ToArray();
        _parameters["limit"] = limit;

        var sql = new StringBuilder();
        sql.Append("SELECT ").AppendJoin(", ", select).Append('\n');
        sql.Append("FROM ").Append(Table(_base.Source)).Append(" t0");
        foreach (var join in _joins) sql.Append('\n').Append("LEFT JOIN ").Append(Table(join.Entity.Source)).Append(' ').Append(join.Alias).Append(" ON ").Append(join.On);
        sql.Append('\n').Append("WHERE ").AppendJoin(" AND ", where);
        if (groupBy.Count > 0 && metrics.Count > 0) sql.Append('\n').Append("GROUP BY ").AppendJoin(", ", groupBy);
        if (order.Count > 0) sql.Append('\n').Append("ORDER BY ").AppendJoin(", ", order);
        sql.Append('\n').Append("LIMIT @limit");
        return new CompiledQuery(sql.ToString(), _parameters, columns, currency);
    }

    /// <summary>
    /// <c>status</c> is the base entity's; <c>customer.country</c> follows the base's relationship named <c>customer</c>, or else the
    /// only shortest path to the entity named <c>customer</c>.
    /// </summary>
    private (Attribute Attribute, string Alias)? Resolve(string reference, string field)
    {
        var dot = reference.LastIndexOf('.');
        var (path, name) = dot < 0 ? ("", reference) : (reference[..dot], reference[(dot + 1)..]);
        Entity entity;
        string alias;
        if (path.Length == 0 || path == _base.Name) (entity, alias) = (_base, "t0");
        else
        {
            var joined = JoinTo(path, field);
            if (joined is null) return null;
            (entity, alias) = (joined.Entity, joined.Alias);
        }

        if (!_attributes.TryGetValue(entity.Name + "." + name, out var attribute)) { Error(field, "unknown_attribute", $"'{entity.Name}' has no attribute '{name}'."); return null; }
        if (!Allowed(attribute.Permission) || !Allowed(entity.Permission)) { Error(field, "forbidden", $"'{reference}' needs a permission the user lacks."); return null; }
        if (attribute.PersonalData && !Allowed(_model.Options.PersonalDataPermission)) { Error(field, "personal_data", $"'{reference}' is personal data."); return null; }
        return (attribute, alias);
    }

    private Join? JoinTo(string path, string field)
    {
        if (_byReference.TryGetValue(path, out var existing)) return existing;

        // Steps that never multiply the base's rows: many-to-one and one-to-one forwards, one-to-many backwards.
        IEnumerable<(Relationship R, Entity To, string FromColumn, string ToColumn)> Steps(Entity from) =>
            _model.Relationships.Where(r => r.From == from.Name && r.Cardinality != Cardinality.OneToMany).Select(r => (r, _model.Entities[r.To], r.FromColumn, r.ToColumn))
                .Concat(_model.Relationships.Where(r => r.To == from.Name && r.Cardinality == Cardinality.OneToMany).Select(r => (r, _model.Entities[r.From], r.ToColumn, r.FromColumn)));

        List<(Relationship R, Entity To, string FromColumn, string ToColumn)>? route = null;
        var direct = Steps(_base).Where(s => s.R.Name == path).ToList();
        if (direct.Count == 1) route = [direct[0]];
        else
        {
            var frontier = new List<List<(Relationship, Entity, string, string)>>([[]]);
            for (var depth = 0; depth < 4 && route is null; depth++)
            {
                var next = new List<List<(Relationship, Entity, string, string)>>();
                foreach (var r in frontier)
                {
                    var at = r.Count == 0 ? _base : r[^1].Item2;
                    foreach (var s in Steps(at).Where(s => s.To != _base && r.All(x => x.Item2 != s.To))) next.Add([.. r, s]);
                }

                var hits = next.Where(r => r[^1].Item2.Name == path).ToList();
                if (hits.Count > 1) { Error(field, "ambiguous", $"'{path}' is reached in more than one way; name the relationship."); return null; }
                if (hits.Count == 1) route = hits[0];
                frontier = next;
            }
        }

        if (route is null) { Error(field, "unknown_entity", $"'{path}' is not related to '{_base.Name}'."); return null; }

        var fromAlias = "t0";
        var fromPath = "";
        Join? last = null;
        foreach (var (_, to, fromColumn, toColumn) in route)
        {
            var stepPath = fromPath.Length == 0 ? to.Name : fromPath + "/" + to.Name;
            last = _joins.FirstOrDefault(j => j.Path == stepPath);
            if (last is null)
            {
                var alias = "t" + (_joins.Count + 1).ToString(CultureInfo.InvariantCulture);
                var on = $"{alias}.{Quote(to.TenantColumn)} = @tenant AND {alias}.{Quote(toColumn)} = {fromAlias}.{Quote(fromColumn)}";
                if (to.CompanyColumn is not null) on += $" AND {alias}.{Quote(to.CompanyColumn)} = ANY(@companies)";
                last = new Join(stepPath, to, alias, on);
                _joins.Add(last);
            }

            (fromAlias, fromPath) = (last.Alias, stepPath);
        }

        _byReference[path] = last!;
        return last;
    }

    private readonly Dictionary<string, Join> _byReference = new(StringComparer.Ordinal);

    private string Aggregate(Metric metric, string expression, List<string> conditions)
    {
        var filter = conditions.Count == 0 ? "" : $" FILTER (WHERE {string.Join(" AND ", conditions)})";
        var counted = metric.Expression.Text is "" or "*" ? "*" : expression;
        return metric.Aggregation switch
        {
            Aggregation.Sum => $"COALESCE(SUM({expression}){filter}, 0)",
            Aggregation.Count => $"COUNT({counted}){filter}",
            Aggregation.CountDistinct => $"COUNT(DISTINCT {expression}){filter}",
            Aggregation.Average => $"AVG({expression}){filter}",
            Aggregation.Min => $"MIN({expression}){filter}",
            Aggregation.Max => $"MAX({expression}){filter}",
            _ => throw new ArgumentOutOfRangeException(nameof(metric)),
        };
    }

    private string Grain(string expression, ValueType type, TimeGrain grain)
    {
        // An instant is grouped by the day it falls on in the company's zone; a business date is already that day.
        var local = type == ValueType.Instant ? $"({expression} AT TIME ZONE {Parameter(_context.TimeZone)})" : $"{expression}::timestamp";
        var shift = _context.FiscalYearStartMonth - 1;
        return grain switch
        {
            TimeGrain.Day => $"date_trunc('day', {local})::date",
            TimeGrain.Week => $"date_trunc('week', {local})::date",
            TimeGrain.Month => $"date_trunc('month', {local})::date",
            TimeGrain.Quarter => $"date_trunc('quarter', {local})::date",
            TimeGrain.Year => $"date_trunc('year', {local})::date",
            TimeGrain.FiscalQuarter => shift == 0 ? $"date_trunc('quarter', {local})::date" : $"(date_trunc('quarter', {local} - make_interval(months => {shift})) + make_interval(months => {shift}))::date",
            TimeGrain.FiscalYear => shift == 0 ? $"date_trunc('year', {local})::date" : $"(date_trunc('year', {local} - make_interval(months => {shift})) + make_interval(months => {shift}))::date",
            _ => throw new ArgumentOutOfRangeException(nameof(grain)),
        };
    }

    private string? Condition(Attribute attribute, string expression, FilterOperator op, IReadOnlyList<object?> values, string field)
    {
        int Needs(int n)
        {
            if (values.Count != n) Error(field, "wrong_value_count", $"'{attribute.Name}' {op} takes {n} value(s).");
            return values.Count;
        }

        if (op is FilterOperator.IsNull or FilterOperator.IsNotNull)
            return Needs(0) == 0 ? $"{expression} {(op == FilterOperator.IsNull ? "IS NULL" : "IS NOT NULL")}" : null;

        var converted = new List<object?>();
        foreach (var v in values)
        {
            var c = Convert(attribute, v, field);
            if (c is Invalid) return null;
            converted.Add(c);
        }

        if (op is FilterOperator.Equals or FilterOperator.In && attribute.Values is { } allowed)
        {
            foreach (var v in converted.OfType<string>())
                if (!allowed.Contains(v, StringComparer.Ordinal)) { Error(field, "unknown_value", $"'{v}' is not a value of '{attribute.Name}'."); return null; }
        }

        switch (op)
        {
            case FilterOperator.Equals:
                if (Needs(1) != 1) return null;
                return converted[0] is null ? $"{expression} IS NULL" : $"{expression} = {Parameter(converted[0])}";
            case FilterOperator.NotEquals:
                if (Needs(1) != 1) return null;
                return $"{expression} IS DISTINCT FROM {Parameter(converted[0])}";
            case FilterOperator.In or FilterOperator.NotIn:
                if (converted.Count == 0) { Error(field, "wrong_value_count", $"'{attribute.Name}' {op} takes at least one value."); return null; }
                if (converted.Any(v => v is null)) { Error(field, "null_in_list", "A list of values cannot hold null; use IsNull."); return null; }
                var array = Parameter(TypedArray(attribute.Type, converted));
                return op == FilterOperator.In ? $"{expression} = ANY({array})" : $"NOT ({expression} = ANY({array}))";
            case FilterOperator.GreaterThan or FilterOperator.GreaterOrEqual or FilterOperator.LessThan or FilterOperator.LessOrEqual:
                if (Needs(1) != 1) return null;
                if (attribute.Type is ValueType.Text or ValueType.Boolean or ValueType.Identifier) { Error(field, "not_ordered", $"'{attribute.Name}' cannot be compared by size."); return null; }
                var symbol = op switch { FilterOperator.GreaterThan => ">", FilterOperator.GreaterOrEqual => ">=", FilterOperator.LessThan => "<", _ => "<=" };
                return $"{expression} {symbol} {Parameter(converted[0])}";
            case FilterOperator.Between:
                if (Needs(2) != 2) return null;
                if (attribute.Type is ValueType.Text or ValueType.Boolean or ValueType.Identifier) { Error(field, "not_ordered", $"'{attribute.Name}' cannot be compared by size."); return null; }
                return $"{expression} BETWEEN {Parameter(converted[0])} AND {Parameter(converted[1])}";
            case FilterOperator.Contains:
                if (Needs(1) != 1) return null;
                if (attribute.Type != ValueType.Text) { Error(field, "not_text", $"'{attribute.Name}' is not text."); return null; }
                var text = ((string)converted[0]!).Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal);
                return $"{expression} ILIKE {Parameter("%" + text + "%")} ESCAPE '\\'";
            default:
                Error(field, "unknown_operator", $"Unknown operator {op}.");
                return null;
        }
    }

    private sealed class Invalid { public static readonly Invalid Value = new(); }

    private object? Convert(Attribute attribute, object? value, string field)
    {
        if (value is null) return null;
        try
        {
            return attribute.Type switch
            {
                ValueType.Text => value as string ?? System.Convert.ToString(value, CultureInfo.InvariantCulture),
                ValueType.Number or ValueType.Money => value is string s ? decimal.Parse(s, NumberStyles.Number, CultureInfo.InvariantCulture) : System.Convert.ToDecimal(value, CultureInfo.InvariantCulture),
                ValueType.Date => value switch { DateOnly d => d, DateTime dt => DateOnly.FromDateTime(dt), string s => DateOnly.ParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture), _ => throw new FormatException() },
                ValueType.Instant => value switch { DateTimeOffset o => o.ToUniversalTime(), DateTime dt when dt.Kind == DateTimeKind.Utc => new DateTimeOffset(dt), string s => DateTimeOffset.Parse(s, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal).ToUniversalTime(), _ => throw new FormatException() },
                ValueType.Boolean => value is string s ? bool.Parse(s) : (bool)value,
                ValueType.Identifier => value switch { Guid g => g, string s => Guid.Parse(s), _ => throw new FormatException() },
                _ => throw new FormatException(),
            };
        }
        catch (Exception e) when (e is FormatException or InvalidCastException or OverflowException)
        {
            Error(field, "wrong_type", $"'{value}' is not a valid {attribute.Type.ToString().ToLowerInvariant()} for '{attribute.Name}'.");
            return Invalid.Value;
        }
    }

    private static object TypedArray(ValueType type, List<object?> values) => type switch
    {
        ValueType.Number or ValueType.Money => values.Cast<decimal>().ToArray(),
        ValueType.Date => values.Cast<DateOnly>().ToArray(),
        ValueType.Instant => values.Cast<DateTimeOffset>().ToArray(),
        ValueType.Boolean => values.Cast<bool>().ToArray(),
        ValueType.Identifier => values.Cast<Guid>().ToArray(),
        _ => values.Cast<string>().ToArray(),
    };

    private string Parameter(object? value)
    {
        var name = "p" + _parameters.Count.ToString(CultureInfo.InvariantCulture);
        _parameters[name] = value;
        return "@" + name;
    }

    private bool Allowed(string? permission) => permission is null || _context.Permissions.Contains(permission);

    private void Error(string field, string code, string message) => Errors.Add(new QueryError(field, code, message));

    internal static string Quote(string identifier) => "\"" + identifier.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";

    private static string Table(string source) => string.Join('.', source.Split('.').Select(Quote));
}
