using Microsoft.Extensions.DependencyInjection;

namespace Lexicon.Tests;

internal static class SalesModel
{
    public static readonly Guid Tenant = Guid.Parse("01900000-0000-7000-8000-000000000001");
    public static readonly Guid Company = Guid.Parse("01900000-0000-7000-8000-0000000000c1");
    public static readonly Guid OtherCompany = Guid.Parse("01900000-0000-7000-8000-0000000000c2");

    public static QueryContext Context(params string[] permissions) =>
        new(Tenant, [Company], new HashSet<string>(permissions.Length == 0 ? ["sales.read"] : permissions))
        {
            BaseCurrencies = new Dictionary<Guid, string> { [Company] = "EUR", [OtherCompany] = "USD" },
        };

    public static ServiceProvider Build(Action<IServiceCollection>? extra = null)
    {
        var services = new ServiceCollection();
        services.AddLexicon();
        services.AddLexiconModel("core", m => m
            .Entity(new Entity("customer", "core.parties", Wording.Of("Customer", "Klient")) { CompanyColumn = null })
            .Attribute(new Attribute("customer", "name", "name", ValueType.Text, Wording.Of("Name")) { PersonalData = true })
            .Attribute(new Attribute("customer", "country", "country_code", ValueType.Text, Wording.Of("Country", "Riik"))));
        services.AddLexiconModel("sales", m => m
            .Entity(new Entity("invoice", "sales.invoices", Wording.Of("Invoice", "Arve")) { Permission = "sales.read" })
            .Attribute(new Attribute("invoice", "status", "status", ValueType.Text, Wording.Of("Status")) { Values = ["draft", "issued", "paid"] })
            .Attribute(new Attribute("invoice", "issue_date", "issue_date", ValueType.Date, Wording.Of("Issue date")))
            .Attribute(new Attribute("invoice", "created_at", "created_at", ValueType.Instant, Wording.Of("Created")))
            .Attribute(new Attribute("invoice", "total", "total_base", ValueType.Money, Wording.Of("Total")) { Groupable = false })
            .Attribute(new Attribute("invoice", "number", "number", ValueType.Text, Wording.Of("Number")) { Groupable = false })
            .Relationship(new Relationship("customer", "invoice", "customer_id", "customer", Cardinality.ManyToOne))
            .Metric(new Metric("revenue", "invoice", Aggregation.Sum, "total_base", Wording.Of("Revenue", "Müügitulu"))
            {
                Money = true, TimeAttribute = "issue_date", Alternatives = ["invoice_count"],
                Filters = [new MetricFilter("status", FilterOperator.In, ["issued", "paid"])],
            })
            .Metric(new Metric("invoice_count", "invoice", Aggregation.Count, "*", Wording.Of("Invoices")) { TimeAttribute = "issue_date" })
            .Metric(new Metric("margin", "invoice", Aggregation.Sum, "{t}.total_base - {t}.cost_base", Wording.Of("Margin")) { Money = true, Permission = "sales.margin" })
            .Example("en", "Revenue by month this year", new SemanticQuery { Metrics = ["revenue"], Dimensions = [new DimensionRef("issue_date", TimeGrain.Month)] }));
        extra?.Invoke(services);
        return services.BuildServiceProvider();
    }
}
