using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Lexicon.Tests;

public sealed class PgFixture : IAsyncLifetime
{
    private PostgreSqlContainer? _c;
    public bool Available { get; private set; }
    // xUnit rejects a null skip reason even when the test runs, so it is never null.
    public string Reason { get; private set; } = "Docker/Postgres unavailable";
    public NpgsqlDataSource? DataSource { get; private set; }

    public async ValueTask InitializeAsync()
    {
        try
        {
            _c = new PostgreSqlBuilder("postgres:17-alpine").Build();
            await _c.StartAsync();
            DataSource = NpgsqlDataSource.Create(_c.GetConnectionString());
            await using var cmd = DataSource.CreateCommand($$"""
                CREATE SCHEMA core; CREATE SCHEMA sales;
                CREATE TABLE core.parties (tenant_id uuid, id uuid, name text, country_code text, PRIMARY KEY (tenant_id, id));
                CREATE TABLE sales.invoices (tenant_id uuid, id uuid, company_id uuid, customer_id uuid, status text, number text, issue_date date,
                    created_at timestamptz, total_base numeric, cost_base numeric, custom_fields jsonb, PRIMARY KEY (tenant_id, id));
                INSERT INTO core.parties VALUES
                    ('{{SalesModel.Tenant}}', '00000000-0000-0000-0000-0000000000a1', 'Ants', 'EE'),
                    ('{{SalesModel.Tenant}}', '00000000-0000-0000-0000-0000000000a2', 'Jane', 'FI');
                INSERT INTO sales.invoices VALUES
                    ('{{SalesModel.Tenant}}', gen_random_uuid(), '{{SalesModel.Company}}', '00000000-0000-0000-0000-0000000000a1', 'paid', 'A-1', '2026-01-10', '2026-01-31 22:30:00+00', 100, 60, '{"region":"north"}'),
                    ('{{SalesModel.Tenant}}', gen_random_uuid(), '{{SalesModel.Company}}', '00000000-0000-0000-0000-0000000000a1', 'issued', 'A-2', '2026-02-10', '2026-02-10 10:00:00+00', 50, 20, '{"region":"north"}'),
                    ('{{SalesModel.Tenant}}', gen_random_uuid(), '{{SalesModel.Company}}', '00000000-0000-0000-0000-0000000000a2', 'draft', 'A-3', '2026-02-11', '2026-02-11 10:00:00+00', 999, 0, '{"region":"south"}'),
                    ('{{SalesModel.Tenant}}', gen_random_uuid(), '{{SalesModel.OtherCompany}}', '00000000-0000-0000-0000-0000000000a2', 'paid', 'B-1', '2026-02-12', '2026-02-12 10:00:00+00', 7000, 0, null),
                    (gen_random_uuid(), gen_random_uuid(), '{{SalesModel.Company}}', '00000000-0000-0000-0000-0000000000a2', 'paid', 'X-1', '2026-02-12', '2026-02-12 10:00:00+00', 5000, 0, null);
                """);
            await cmd.ExecuteNonQueryAsync();
            Available = true;
        }
        catch (Exception ex) { Reason = "Docker/Postgres unavailable: " + ex.GetType().Name; }
    }

    public async ValueTask DisposeAsync()
    {
        if (DataSource is not null) await DataSource.DisposeAsync();
        if (_c is not null) await _c.DisposeAsync();
    }
}

public sealed class PostgresTests(PgFixture pg) : IClassFixture<PgFixture>
{
    private async Task<List<object?[]>> Run(SemanticQuery query, QueryContext? context = null, ServiceProvider? provider = null)
    {
        var compiled = await (provider ?? SalesModel.Build()).GetRequiredService<ISemanticCompiler>().CompileAsync(query, context ?? SalesModel.Context());
        await using var cmd = pg.DataSource!.CreateCommand(compiled.Sql);
        foreach (var (name, value) in compiled.Parameters) cmd.Parameters.AddWithValue(name, value ?? DBNull.Value);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<object?[]>();
        while (await reader.ReadAsync())
        {
            var row = new object?[reader.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
            rows.Add(row);
        }

        return rows;
    }

    [Fact]
    public async Task Revenue_by_country_counts_only_the_tenants_company_and_its_metric_filter()
    {
        Assert.SkipUnless(pg.Available, pg.Reason);
        var rows = await Run(new SemanticQuery { Metrics = ["revenue", "invoice_count"], Dimensions = [new DimensionRef("customer.country")] });
        Assert.Equal(2, rows.Count);
        Assert.Equal(["EE", 150m, 2L], rows[0]);
        Assert.Equal(["FI", 0m, 1L], rows[1]);   // the draft is an invoice but not revenue
    }

    [Fact]
    public async Task Month_grains_follow_the_company_zone_and_filters_run()
    {
        Assert.SkipUnless(pg.Available, pg.Reason);
        var context = SalesModel.Context() with { TimeZone = "Europe/Tallinn" };
        var rows = await Run(new SemanticQuery
        {
            Metrics = ["invoice_count"],
            Dimensions = [new DimensionRef("created_at", TimeGrain.Month)],
            Filters = [new Filter("status", FilterOperator.In, ["paid", "issued"]), new Filter("number", FilterOperator.Contains, ["a-"])],
            Period = new DateRange(new DateOnly(2026, 1, 1), new DateOnly(2026, 3, 31)),
        }, context);

        // A-1 was created at 22:30 UTC on 31 January: 1 February in Tallinn.
        Assert.Equal([new DateOnly(2026, 2, 1), 2L], Assert.Single(rows).Select(v => v is DateTime d ? DateOnly.FromDateTime(d) : v));
    }

    [Fact]
    public async Task Custom_fields_and_listing_fields_run()
    {
        Assert.SkipUnless(pg.Available, pg.Reason);
        var provider = SalesModel.Build();
        provider.GetRequiredService<InMemoryTenantModelSource>().Set(SalesModel.Tenant,
            [new Attribute("invoice", "region", "{t}.custom_fields->>'region'", ValueType.Text, Wording.Of("Region"))]);
        var byRegion = await Run(new SemanticQuery { Metrics = ["revenue"], Dimensions = [new DimensionRef("region")] }, provider: provider);
        Assert.Equal(["north", 150m], byRegion[0]);

        var list = await Run(new SemanticQuery { Fields = ["invoice.number", "customer.country"], OrderBy = [new OrderBy("invoice.number", true)], Limit = 2 });
        Assert.Equal([["A-3", "FI"], ["A-2", "EE"]], list);
    }
}
