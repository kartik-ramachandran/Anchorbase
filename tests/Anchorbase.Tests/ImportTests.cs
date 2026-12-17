using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Anchorbase.Api.Import;
using Microsoft.Data.Sqlite;
using Npgsql;

namespace Anchorbase.Tests;

public sealed class ImportTests(TestHost host) : IClassFixture<TestHost>
{
    // ---------------------------------------------------------------- The SQL parser

    private const string PgDump = """
        --
        -- PostgreSQL database dump
        --
        SET statement_timeout = 0;
        CREATE TYPE public.tier AS ENUM ('gold', 'silver', 'bronze');
        CREATE FUNCTION public.touch() RETURNS trigger LANGUAGE plpgsql AS $$
        BEGIN NEW.updated := now(); RETURN NEW; END; $$;
        CREATE TABLE public.customers (
            id integer NOT NULL,
            full_name character varying(120) NOT NULL,
            tier public.tier,
            balance numeric(12,2),
            active boolean DEFAULT true,
            joined date,
            seen_at timestamp with time zone,
            prefs jsonb
        );
        CREATE TABLE public.orders (
            order_id bigint NOT NULL,
            customer_id integer REFERENCES public.customers(id),
            status text CHECK (status IN ('open', 'shipped')),
            total numeric
        );
        COPY public.customers (id, full_name, tier, balance, active, joined, seen_at, prefs) FROM stdin;
        """ + "\n" +
        "1\tAroha Ngata\tgold\t1500.50\tt\t2024-03-01\t2026-12-01 09:30:00+13\t{\"theme\": \"dark\"}\n" +
        "2\tTama \"TJ\" Jones\tsilver\t\\N\tf\t\\N\t\\N\t\\N\n" +
        "3\tLine\\tWith Tab\tbronze\t0\tt\t2025-01-31\t2026-01-01 00:00:00+00\t[]\n" +
        "\\.\n" + """
        INSERT INTO public.orders (order_id, customer_id, status, total) VALUES (10, 1, 'open', 99.5), (11, 2, 'shipped', -3);
        ALTER TABLE ONLY public.customers ADD CONSTRAINT customers_pkey PRIMARY KEY (id);
        ALTER TABLE ONLY public.orders ADD CONSTRAINT orders_pkey PRIMARY KEY (order_id);
        CREATE INDEX idx ON public.orders (status);
        """;

    [Fact]
    public void Parses_a_pg_dump_with_copy_enums_and_late_primary_keys()
    {
        var r = SqlScriptParser.Parse(PgDump);
        Assert.Equal(["customers", "orders"], r.Tables.Select(t => t.Name).ToArray());

        var customers = r.Tables[0];
        Assert.Equal(["id"], customers.PrimaryKey);
        Assert.Equal(["gold", "silver", "bronze"], customers.Column("tier")!.Values);
        Assert.Equal(3, customers.Rows.Count);
        Assert.Equal("Tama \"TJ\" Jones", customers.Rows[1][1]);
        Assert.Equal("Line\tWith Tab", customers.Rows[2][1]);
        Assert.Null(customers.Rows[1][3]);
        Assert.Equal("datetime", TypeMap.FromSql(customers.Column("seen_at")!.Type));
        Assert.Equal("number", TypeMap.FromSql(customers.Column("balance")!.Type));
        Assert.Equal("json", TypeMap.FromSql(customers.Column("prefs")!.Type));

        var orders = r.Tables[1];
        Assert.Equal(["open", "shipped"], orders.Column("status")!.Values);
        Assert.Equal(-3L, orders.Rows[1][3]);
        Assert.Equal("customers", orders.Column("customer_id")!.References); // Foreign keys are kept as references.
        Assert.Contains(r.Skipped, s => s.StartsWith("CREATE FUNCTION"));
        Assert.Contains(r.Skipped, s => s.StartsWith("CREATE INDEX"));
    }

    [Fact]
    public void Parses_mysql_and_sql_server_dialects()
    {
        var mysql = SqlScriptParser.Parse("""
            /*!40101 SET NAMES utf8 */;
            CREATE TABLE `people` (
              `id` int(11) NOT NULL AUTO_INCREMENT,
              `name` varchar(255) COLLATE utf8mb4_unicode_ci NOT NULL,
              `is_admin` tinyint(1) DEFAULT '0',
              PRIMARY KEY (`id`),
              KEY `name_idx` (`name`)
            ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4;
            INSERT INTO `people` VALUES (1,'O\'Brien',1),(2,'Back\\slash',0);
            """);
        var people = Assert.Single(mysql.Tables);
        Assert.Equal(["id"], people.PrimaryKey);
        Assert.Equal("O'Brien", people.Rows[0][1]);
        Assert.Equal("Back\\slash", people.Rows[1][1]);
        Assert.Equal("boolean", TypeMap.FromSql(people.Column("is_admin")!.Type));

        var mssql = SqlScriptParser.Parse("""
            CREATE TABLE [dbo].[Staff] (
                [StaffId] INT IDENTITY(1,1) NOT NULL PRIMARY KEY,
                [FullName] NVARCHAR(100) NOT NULL,
                [StartedOn] DATETIME2 NULL
            )
            GO
            INSERT INTO [dbo].[Staff] ([StaffId], [FullName], [StartedOn]) VALUES (1, N'Mere Kahu', '2024-02-01T08:00:00')
            GO
            """);
        var staff = Assert.Single(mssql.Tables);
        Assert.Equal("Staff", staff.Name);
        Assert.Equal(["StaffId"], staff.PrimaryKey);
        Assert.Equal("Mere Kahu", staff.Rows[0][1]);
        Assert.Equal("datetime", TypeMap.FromSql(staff.Column("StartedOn")!.Type));
    }

    [Fact]
    public void Names_become_snake_case()
    {
        Assert.Equal("order_lines", TypeMap.Name("OrderLines"));
        Assert.Equal("t_2024_sales", TypeMap.Name("2024 Sales"));
        Assert.Equal("staff_id", TypeMap.Name("StaffID"));
        Assert.Equal("customer_email", TypeMap.Name("Customer-Email"));
    }

    // ---------------------------------------------------------------- Through the API

    private static object Sql(string text, string? schema = null) => new { source = new { kind = "sql", text, targetSchema = schema } };

    [Fact]
    public async Task A_sql_script_imports_into_its_own_schema_and_can_run_twice()
    {
        var p = await host.CreateProjectAsync();
        var preview = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/preview", Sql(PgDump, "legacy"))).Json();
        var tables = preview["tables"]!.AsArray();
        Assert.Equal("legacy.customers", tables[0]!["name"]!.GetValue<string>());
        Assert.Equal(3, tables[0]!["readyRows"]!.GetValue<int>());
        Assert.Equal("id", tables[0]!["idColumn"]!.GetValue<string>());

        // Nothing is written by a preview.
        Assert.Empty((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections")).Json()).AsArray());

        var applied = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/apply", Sql(PgDump, "legacy"))).Json();
        Assert.Equal(5, applied["inserted"]!.GetValue<int>());

        var aroha = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/legacy.customers/records/1")).Json();
        Assert.Equal("Aroha Ngata", aroha["data"]!["full_name"]!.GetValue<string>());
        Assert.Equal("gold", aroha["data"]!["tier"]!.GetValue<string>());
        Assert.True(aroha["data"]!["active"]!.GetValue<bool>());
        Assert.Equal("2026-11-30T20:30:00Z", aroha["data"]!["seen_at"]!.GetValue<string>());
        Assert.Equal("dark", aroha["data"]!["prefs"]!["theme"]!.GetValue<string>());

        // The enum is enforced from now on.
        var bad = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/legacy.customers/records",
            new { data = new { id = 9, full_name = "X", tier = "platinum" } });
        Assert.Equal((HttpStatusCode)422, bad.StatusCode);

        // Running it again adds nothing and breaks nothing.
        var again = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/apply", Sql(PgDump, "legacy"))).Json();
        Assert.Equal(0, again["inserted"]!.GetValue<int>());
        Assert.Equal(3, again["tables"]![0]!["alreadyThere"]!.GetValue<int>());

        var audit = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit?limit=1000")).Json()).AsArray();
        Assert.Contains(audit, e => e!["action"]!.GetValue<string>() == "import.completed");
        Assert.Equal(5, audit.Count(e => e!["action"]!.GetValue<string>() == "record.created"));
        Assert.True((await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/audit/verify")).Json())["valid"]!.GetValue<bool>());
    }

    [Fact]
    public async Task A_table_with_different_columns_is_not_overwritten_but_can_be_renamed()
    {
        var p = await host.CreateProjectAsync();
        (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", new
        {
            name = "customers", fields = new object[] { new { name = "nickname", type = "string" } },
        })).EnsureSuccessStatusCode();

        var preview = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/preview", Sql(PgDump))).Json();
        Assert.Contains("already exists", preview["tables"]![0]!["problem"]!.GetValue<string>());

        var applied = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/apply", new
        {
            source = new { kind = "sql", text = PgDump },
            tables = new[] { "customers" },
            rename = new Dictionary<string, string> { ["customers"] = "old_customers" },
        })).Json();
        Assert.Equal("old_customers", applied["tables"]![0]!["name"]!.GetValue<string>());
        Assert.Equal(3, applied["inserted"]!.GetValue<int>());
    }

    [Fact]
    public async Task A_csv_file_imports_with_types_worked_out_from_the_values()
    {
        var p = await host.CreateProjectAsync();
        const string csv = "Address,Bedrooms,Price,Sold,Listed On\n\"12 Kauri Rd, Ponsonby\",3,1250000.5,true,2026-11-02\n5 Rata St,4,980000,false,2026-10-15\n";
        var res = await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/apply",
            new { source = new { kind = "csv", text = csv, tableName = "Listings" } });
        var body = await res.Json();
        Assert.Equal(2, body["inserted"]!.GetValue<int>());

        var collection = (await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections")).Json())[0]!;
        Assert.Equal("listings", collection["name"]!.GetValue<string>());
        var types = collection["fields"]!.AsArray().ToDictionary(f => f!["name"]!.GetValue<string>(), f => f!["type"]!.GetValue<string>());
        Assert.Equal("string", types["address"]);
        Assert.Equal("integer", types["bedrooms"]);
        Assert.Equal("number", types["price"]);
        Assert.Equal("boolean", types["sold"]);
        Assert.Equal("date", types["listed_on"]);

        var rows = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/listings/records?address=12%20Kauri%20Rd%2C%20Ponsonby")).Json();
        Assert.Equal(3, rows[0]!["data"]!["bedrooms"]!.GetValue<long>());
    }

    [Fact]
    public async Task A_live_sqlite_database_imports_with_its_keys()
    {
        var file = Path.Combine(Path.GetTempPath(), $"ab-src-{Guid.NewGuid():N}.db");
        try
        {
            await using (var conn = new SqliteConnection($"Data Source={file}"))
            {
                await conn.OpenAsync();
                var cmd = conn.CreateCommand();
                cmd.CommandText = """
                    CREATE TABLE Suburbs (SuburbId INTEGER PRIMARY KEY, Name TEXT NOT NULL, MedianPrice REAL);
                    INSERT INTO Suburbs VALUES (1, 'Ponsonby', 1850000), (2, 'Onehunga', 1100000.5);
                    CREATE TABLE notes (body TEXT);
                    INSERT INTO notes VALUES ('no key here');
                    """;
                await cmd.ExecuteNonQueryAsync();
            }

            SqliteConnection.ClearAllPools();
            var p = await host.CreateProjectAsync();
            var res = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/apply", new
            {
                source = new { kind = "database", engine = "sqlite", connectionString = $"Data Source={file}", targetSchema = "geo" },
            })).Json();
            Assert.Equal(3, res["inserted"]!.GetValue<int>());

            var ponsonby = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/geo.suburbs/records/1")).Json();
            Assert.Equal("Ponsonby", ponsonby["data"]!["name"]!.GetValue<string>());
            Assert.Equal(1850000m, ponsonby["data"]!["median_price"]!.GetValue<decimal>());
            var notes = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/geo.notes/records")).Json();
            Assert.Single(notes.AsArray());
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }

    [Fact]
    public async Task A_live_postgresql_database_imports_enums_and_keys()
    {
        var baseCs = Environment.GetEnvironmentVariable("ANCHORBASE_TEST_PG");
        if (string.IsNullOrWhiteSpace(baseCs)) return; // Runs only against the PostgreSQL test container.

        var dbName = $"ab_src_{Guid.NewGuid():N}";
        await using (var admin = new NpgsqlConnection($"{baseCs};Database=postgres"))
        {
            await admin.OpenAsync();
            // Other tests create project databases at the same time; PostgreSQL refuses two copies of template1 at once.
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await new NpgsqlCommand($"CREATE DATABASE {dbName}", admin).ExecuteNonQueryAsync();
                    break;
                }
                catch (PostgresException e) when (e.SqlState == "55006" && attempt < 20)
                {
                    await Task.Delay(250 * attempt);
                }
            }
        }

        var cs = $"{baseCs};Database={dbName}";
        try
        {
            await using (var conn = new NpgsqlConnection(cs))
            {
                await conn.OpenAsync();
                await new NpgsqlCommand("""
                    CREATE TYPE grade AS ENUM ('a', 'b', 'c');
                    CREATE TABLE inspections (id uuid PRIMARY KEY, grade grade NOT NULL, done_at timestamptz, tags text[], meta jsonb);
                    INSERT INTO inspections VALUES
                      ('6f1c1c6e-0000-4000-8000-000000000001', 'a', '2026-12-01T00:00:00Z', ARRAY['roof','wiring'], '{"by":"Mere"}'),
                      ('6f1c1c6e-0000-4000-8000-000000000002', 'c', NULL, NULL, NULL);
                    """, conn).ExecuteNonQueryAsync();
            }

            var p = await host.CreateProjectAsync();
            var preview = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/preview", new
            {
                source = new { kind = "database", engine = "postgresql", connectionString = cs },
            })).Json();
            var grade = preview["tables"]![0]!["fields"]!.AsArray().Single(f => f!["name"]!.GetValue<string>() == "grade")!;
            Assert.Equal(["a", "b", "c"], grade["values"]!.AsArray().Select(v => v!.GetValue<string>()).ToArray());

            var applied = await (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/import/apply", new
            {
                source = new { kind = "database", engine = "postgresql", connectionString = cs },
            })).Json();
            Assert.Equal(2, applied["inserted"]!.GetValue<int>());

            var row = await (await p.Owner.GetAsync($"/v1/projects/{p.Id}/collections/inspections/records/6f1c1c6e-0000-4000-8000-000000000001")).Json();
            Assert.Equal("roof", row["data"]!["tags"]![0]!.GetValue<string>());
            Assert.Equal("Mere", row["data"]!["meta"]!["by"]!.GetValue<string>());
            Assert.Equal("2026-12-01T00:00:00Z", row["data"]!["done_at"]!.GetValue<string>());
        }
        finally
        {
            await using (var source = new NpgsqlConnection(cs)) NpgsqlConnection.ClearPool(source);
            await using var admin = new NpgsqlConnection($"{baseCs};Database=postgres");
            await admin.OpenAsync();
            // Dropping waits on other tests creating databases: give it as long as the server gives its own.
            await new NpgsqlCommand($"DROP DATABASE IF EXISTS {dbName} WITH (FORCE)", admin) { CommandTimeout = 300 }.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Agents_cannot_import()
    {
        var p = await host.CreateProjectAsync();
        var agent = await host.CreateAgentAsync(p, new { name = "a", kind = "agent", grants = new[] { new { collection = "*", read = true, write = true } } });
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.PostAsJsonAsync($"/v1/projects/{p.Id}/import/preview", Sql(PgDump))).StatusCode);
    }

    // ---------------------------------------------------------------- Schemas

    [Fact]
    public async Task Schemas_group_tables_and_a_key_can_be_granted_a_whole_schema()
    {
        var p = await host.CreateProjectAsync();
        object Table(string name) => new { name, fields = new object[] { new { name = "title", type = "string" } } };
        Assert.Equal(HttpStatusCode.Created, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", Table("sales.orders"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", Table("sales.leads"))).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", Table("notes"))).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", Table("public.notes2"))).StatusCode);
        Assert.Equal((HttpStatusCode)422, (await p.Owner.PostAsJsonAsync($"/v1/projects/{p.Id}/collections", Table("a.b.c"))).StatusCode);

        var sales = await host.CreateAgentAsync(p, new { name = "sales agent", kind = "agent", grants = new[] { new { collection = "sales.*", read = true, write = true, requireApproval = false } } });
        var names = (await (await sales.GetAsync($"/v1/projects/{p.Id}/collections")).Json()).AsArray().Select(c => c!["name"]!.GetValue<string>()).ToList();
        Assert.Equal(["sales.leads", "sales.orders"], names);

        Assert.Equal(HttpStatusCode.Created, (await sales.PostAsJsonAsync($"/v1/projects/{p.Id}/collections/sales.leads/records", new { data = new { title = "Lead" } })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await sales.GetAsync($"/v1/projects/{p.Id}/collections/notes/records")).StatusCode);
    }
}
