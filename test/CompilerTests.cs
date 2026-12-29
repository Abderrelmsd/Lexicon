using Microsoft.Extensions.DependencyInjection;

namespace Lexicon.Tests;

public sealed class CompilerTests
{
    private static async Task<CompiledQuery> Compile(SemanticQuery query, QueryContext? context = null, ServiceProvider? provider = null) =>
        await (provider ?? SalesModel.Build()).GetRequiredService<ISemanticCompiler>().CompileAsync(query, context ?? SalesModel.Context());

    private static async Task<IReadOnlyList<QueryError>> Refusal(SemanticQuery query, QueryContext? context = null, ServiceProvider? provider = null) =>
        (await Assert.ThrowsAsync<SemanticQueryException>(() => Compile(query, context, provider))).Errors;

    [Fact]
    public async Task Compiles_a_metric_by_a_related_dimension_with_tenant_and_company_on_every_table()
    {
        var q = await Compile(new SemanticQuery
        {
            Metrics = ["revenue"],
            Dimensions = [new DimensionRef("customer.country")],
            Period = new DateRange(new DateOnly(2026, 1, 1), new DateOnly(2026, 12, 31)),
        });

        Assert.Equal("""
            SELECT t1."country_code" AS "customer.country", COALESCE(SUM(t0."total_base") FILTER (WHERE t0."status" = ANY(@p0) AND t0."issue_date" BETWEEN @p1 AND @p2), 0) AS "revenue"
            FROM "sales"."invoices" t0
            LEFT JOIN "core"."parties" t1 ON t1."tenant_id" = @tenant AND t1."id" = t0."customer_id"
            WHERE t0."tenant_id" = @tenant AND t0."company_id" = ANY(@companies)
            GROUP BY 1
            ORDER BY 1
            LIMIT @limit
            """.ReplaceLineEndings("\n"), q.Sql);
        Assert.Equal(new[] { "issued", "paid" }, q.Parameters["p0"]);
        Assert.Equal(new DateOnly(2026, 1, 1), q.Parameters["p1"]);
        Assert.Equal(SalesModel.Tenant, q.Parameters["tenant"]);
        Assert.Equal("EUR", q.Currency);
        Assert.Equal("EUR", q.Columns[1].Currency);
    }

    [Fact]
    public async Task Values_are_always_parameters_never_sql()
    {
        var q = await Compile(new SemanticQuery
        {
            Fields = ["invoice.number"],
            Filters = [new Filter("number", FilterOperator.Contains, ["'; DROP TABLE x; --%"])],
        });

        Assert.DoesNotContain("DROP", q.Sql);
        Assert.Equal("%'; DROP TABLE x; --\\%%", q.Parameters["p0"]);
    }

    [Fact]
    public async Task Floating_point_filter_values_keep_the_number_a_person_means()
    {
        foreach (var total in new object[] { 19.99, 19.99f, 19.99m, "19.99" })
        {
            var q = await Compile(new SemanticQuery { Fields = ["invoice.number"], Filters = [new Filter("total", FilterOperator.Equals, [total])] });
            Assert.Equal(19.99m, q.Parameters["p0"]);
        }
    }

    [Fact]
    public async Task Refuses_unknown_names_with_every_problem_listed()
    {
        var errors = await Refusal(new SemanticQuery
        {
            Metrics = ["revenue", "nonsense"],
            Dimensions = [new DimensionRef("colour"), new DimensionRef("warehouse.name")],
        });

        Assert.Equal(["unknown_metric", "unknown_attribute", "unknown_entity"], errors.Select(e => e.Code));
    }

    [Fact]
    public async Task Refuses_metrics_and_personal_data_without_permission()
    {
        Assert.Contains(await Refusal(new SemanticQuery { Metrics = ["margin"] }), e => e.Code == "forbidden");
        Assert.Contains(await Refusal(new SemanticQuery { Metrics = ["revenue"], Dimensions = [new DimensionRef("customer.name")] }), e => e.Code == "personal_data");
        Assert.Contains(await Refusal(new SemanticQuery { Metrics = ["invoice_count"] }, SalesModel.Context("other.read")), e => e.Code == "forbidden");

        var allowed = await Compile(new SemanticQuery { Metrics = ["margin"], Dimensions = [new DimensionRef("customer.name")] }, SalesModel.Context("sales.read", "sales.margin", "personal_data.read"));
        Assert.Contains("t0.total_base - t0.cost_base", allowed.Sql);
    }

    [Fact]
    public async Task Refuses_money_over_companies_with_different_base_currencies()
    {
        var context = SalesModel.Context() with { Companies = [SalesModel.Company, SalesModel.OtherCompany] };
        Assert.Contains(await Refusal(new SemanticQuery { Metrics = ["revenue"] }, context), e => e.Code == "mixed_currencies");
        Assert.Null((await Compile(new SemanticQuery { Metrics = ["invoice_count"] }, context)).Currency);
    }

    [Fact]
    public async Task Checks_filter_types_operators_and_allowed_values()
    {
        var errors = await Refusal(new SemanticQuery
        {
            Metrics = ["invoice_count"],
            Filters =
            [
                Filter.Is("status", "cancelled"),
                new Filter("issue_date", FilterOperator.GreaterThan, ["yesterday"]),
                new Filter("status", FilterOperator.GreaterThan, ["a"]),
                new Filter("issue_date", FilterOperator.Between, ["2026-01-01"]),
            ],
        });

        Assert.Equal(["unknown_value", "wrong_type", "not_ordered", "wrong_value_count"], errors.Select(e => e.Code));
    }

    [Fact]
    public async Task Groups_dates_by_grain_and_fiscal_year_and_instants_in_the_company_zone()
    {
        var context = SalesModel.Context() with { FiscalYearStartMonth = 7, TimeZone = "Europe/Tallinn" };
        var q = await Compile(new SemanticQuery
        {
            Metrics = ["invoice_count"],
            Dimensions = [new DimensionRef("issue_date", TimeGrain.FiscalYear), new DimensionRef("created_at", TimeGrain.Month)],
        }, context);

        Assert.Contains("(date_trunc('year', t0.\"issue_date\"::timestamp - make_interval(months => 6)) + make_interval(months => 6))::date AS \"issue_date:fiscalyear\"", q.Sql);
        Assert.Contains("date_trunc('month', (t0.\"created_at\" AT TIME ZONE @p0))::date", q.Sql);
        Assert.Equal("Europe/Tallinn", q.Parameters["p0"]);
        Assert.Contains(await Refusal(new SemanticQuery { Metrics = ["invoice_count"], Dimensions = [new DimensionRef("status", TimeGrain.Month)] }), e => e.Code == "grain_on_non_date");
    }

    [Fact]
    public async Task Custom_fields_join_the_model_for_their_tenant_only()
    {
        var provider = SalesModel.Build();
        provider.GetRequiredService<InMemoryTenantModelSource>().Set(SalesModel.Tenant,
            [new Attribute("invoice", "region", "{t}.custom_fields->>'region'", ValueType.Text, Wording.Of("Region"))]);

        var q = await Compile(new SemanticQuery { Metrics = ["invoice_count"], Dimensions = [new DimensionRef("region")] }, provider: provider);
        Assert.Contains("t0.custom_fields->>'region' AS \"region\"", q.Sql);

        var otherTenant = SalesModel.Context() with { Tenant = Guid.NewGuid() };
        Assert.Contains(await Refusal(new SemanticQuery { Metrics = ["invoice_count"], Dimensions = [new DimensionRef("region")] }, otherTenant, provider), e => e.Code == "unknown_attribute");
    }

    [Fact]
    public async Task Orders_by_result_columns_and_bounds_the_limit()
    {
        var q = await Compile(new SemanticQuery { Metrics = ["revenue"], Dimensions = [new DimensionRef("status")], OrderBy = [new OrderBy("revenue", true)], Limit = 5 });
        Assert.Contains("ORDER BY 2 DESC", q.Sql);
        Assert.Equal(5, q.Parameters["limit"]);
        Assert.Contains(await Refusal(new SemanticQuery { Metrics = ["revenue"], Limit = 1_000_000 }), e => e.Code == "out_of_range");
        Assert.Contains(await Refusal(new SemanticQuery { Metrics = ["revenue"], OrderBy = [new OrderBy("profit")] }), e => e.Code == "unknown_field");
    }

    [Fact]
    public void Invalid_models_fail_at_build_with_every_problem()
    {
        var provider = SalesModel.Build(s => s.AddLexiconModel("bad", m => m
            .Metric(new Metric("revenue", "invoice", Aggregation.Sum, "x", Wording.Of("Dup")))
            .Metric(new Metric("orphan", "nowhere", Aggregation.Count, "*", Wording.Of("x")))
            .Metric(new Metric("timed", "invoice", Aggregation.Count, "*", Wording.Of("x")) { TimeAttribute = "status" })));
        var error = Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<SemanticModel>());
        Assert.Contains("'revenue' is defined twice", error.Message);
        Assert.Contains("'orphan' names an unknown entity", error.Message);
        Assert.Contains("time attribute must be a date", error.Message);
    }

    [Fact]
    public async Task Catalog_shows_only_what_the_user_may_query_in_their_language()
    {
        var catalog = SalesModel.Build().GetRequiredService<ISemanticCatalog>();
        var entries = await catalog.DescribeAsync(SalesModel.Context(), "et-EE");
        Assert.Contains(entries, e => e is { Kind: "metric", Name: "revenue", Label: "Müügitulu" });
        Assert.DoesNotContain(entries, e => e.Name == "margin");
        Assert.DoesNotContain(entries, e => e is { Entity: "customer", Name: "name" });
        Assert.Equal("Revenue by month this year", Assert.Single(catalog.Examples("et")).Question);
    }
}
