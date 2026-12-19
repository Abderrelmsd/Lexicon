# Lexicon

The semantic layer: one definition of every entity, attribute, relationship, metric and dimension, used by reports, an AI
assistant and a public API alike. No AI dependency.

## Install

```bash
dotnet add package Lexicon
```

Requires .NET 10. Packages are published to GitHub Packages, so the feed needs signing in: set `GITHUB_USER` and `GITHUB_TOKEN` (a personal access token with `read:packages`) and use the `nuget.config` in this repository as a template.

## Quick start

```csharp
services.AddLexicon();
services.AddLexiconModel("sales", m => m
    .Entity(new Entity("invoice", "sales.invoices", Wording.Of("Invoice")) { Permission = "sales.read" })
    .Attribute(new Attribute("invoice", "issue_date", "issue_date", ValueType.Date, Wording.Of("Issue date")))
    .Attribute(new Attribute("invoice", "total", "total_base", ValueType.Money, Wording.Of("Total")) { Groupable = false })
    .Metric(new Metric("revenue", "invoice", Aggregation.Sum, "total_base", Wording.Of("Revenue"))
        { Money = true, TimeAttribute = "issue_date" }));

var context = new QueryContext(tenantId, [companyId], new HashSet<string> { "sales.read" })
{
    BaseCurrencies = new Dictionary<Guid, string> { [companyId] = "EUR" },
};

var compiled = await compiler.CompileAsync(new SemanticQuery
{
    Metrics = ["revenue"],
    Dimensions = [new DimensionRef("issue_date", TimeGrain.Month)],
    Period = new DateRange(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)),
}, context);

// compiled.Sql is parameterised PostgreSQL, compiled.Parameters holds the values, compiled.Columns describes the result.
```

`compiler` is an `ISemanticCompiler` resolved from the container. Run `compiled.Sql` with your own data access against the read replica.

## What it does

- **Model:** modules contribute with `services.AddLexiconModel("sales", m => m.Entity(...).Attribute(...).Metric(...))`; the
  model is validated once when first resolved. Tenants add attributes at runtime (custom fields) through `ITenantModelSource`.
- **Structured query:** `SemanticQuery` names metrics, dimensions (with time grains, fiscal ones included), filters, a period,
  ordering and a limit. It never carries SQL.
- **Compiler:** `ISemanticCompiler.CompileAsync(query, context)` checks every name, type, operator and allowed value, the
  user's permissions (personal data separately), and returns parameterised PostgreSQL for the read replica, with the tenant
  and company on every table, joins that never multiply rows, metric filters as `FILTER` clauses and money in the base
  currency. Anything wrong is refused with every problem listed (`SemanticQueryException`).
- **Catalog:** `ISemanticCatalog.DescribeAsync(context, culture)` lists what the user may query, in their language, with
  synonyms, allowed values, alternatives and example questions.

## License

MIT. See [LICENSE](LICENSE).
