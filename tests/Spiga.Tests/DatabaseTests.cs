using System.Data;
using System.Reflection;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.Sqlite;
using Spiga.Core.Audit;
using Spiga.Core.Plant;
using Spiga.Core.Security;
using Spiga.Core.Waste;
using Spiga.Data;

namespace Spiga.Tests;

// The application database itself: migrations, the parity of the SQLite and
// SQL Server scripts, the constraints that protect the data whatever the
// code does, the stores against hostile input, concurrency, and the plant
// database files committed with the repository.
public class DatabaseTests
{
    private static readonly string Root = FindRoot();

    private static string FindRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SpigaDashboards.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static async Task<SqliteConnection> OpenAsync(TestApp app) => (SqliteConnection)await app.Db.OpenAsync();

    // ---------- migrations ----------

    private static IReadOnlyList<(string Provider, int Version, string Name)> Scripts()
        => typeof(Migrator).Assembly.GetManifestResourceNames()
            .Where(n => n.Contains(".Migrations.") && n.EndsWith(".sql"))
            .Select(n =>
            {
                var parts = n.Split('.');
                var file = parts[^2];
                return (Provider: parts[^3], Version: int.Parse(file[..file.IndexOf('_')]), Name: file);
            })
            .ToList();

    [Fact]
    public void Each_provider_has_one_script_per_version_up_to_the_current_one()
    {
        foreach (var provider in new[] { "Sqlite", "SqlServer" })
        {
            var versions = Scripts().Where(s => s.Provider == provider).Select(s => s.Version).OrderBy(v => v).ToList();
            Assert.Equal(Enumerable.Range(1, Migrator.CurrentVersion), versions);
        }
        // Same file names on both sides.
        Assert.Equal(
            Scripts().Where(s => s.Provider == "Sqlite").Select(s => s.Name).OrderBy(n => n),
            Scripts().Where(s => s.Provider == "SqlServer").Select(s => s.Name).OrderBy(n => n));
    }

    [Fact]
    public async Task A_new_database_is_at_the_current_version_and_migrating_again_changes_nothing()
    {
        using var app = new TestApp();
        using var c = await OpenAsync(app);
        var versions = (await c.QueryAsync<int>("SELECT Version FROM SchemaVersion ORDER BY Version")).ToList();
        Assert.Equal(Enumerable.Range(1, Migrator.CurrentVersion), versions);

        var tablesBefore = await TablesAsync(c);
        Assert.Equal(0, await new Migrator(app.Db).MigrateAsync());
        Assert.Equal(0, await new Migrator(app.Db).MigrateAsync());
        Assert.Equal(tablesBefore, await TablesAsync(c));
        // The seeds are not duplicated.
        Assert.Equal(1, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Roles WHERE IsSystem = 1"));
        Assert.Equal(13, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM WasteReasons"));
    }

    [Fact]
    public async Task Concurrent_start_ups_on_one_new_database_migrate_it_once()
    {
        // Several PCs (or the web host and a PC) starting at the same moment.
        var path = Path.Combine(Path.GetTempPath(), $"spiga-race-{Guid.NewGuid():N}.db");
        try
        {
            var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(async () =>
            {
                try { return await new Migrator(new AppDb(AppDbOptions.ForSqliteFile(path))).MigrateAsync(); }
                catch (SqliteException) { return -1; }
            })));
            // Whatever happened, a final start-up leaves a complete database.
            await new Migrator(new AppDb(AppDbOptions.ForSqliteFile(path))).MigrateAsync();
            var db = new AppDb(AppDbOptions.ForSqliteFile(path));
            using var c = await db.OpenAsync();
            Assert.Equal(Enumerable.Range(1, Migrator.CurrentVersion), (await c.QueryAsync<int>("SELECT Version FROM SchemaVersion ORDER BY Version")).ToList());
            Assert.Equal(1, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM Roles WHERE IsSystem = 1"));
            Assert.Equal(13, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM WasteReasons"));
        }
        finally
        {
            SqliteFiles.Release(path);
            foreach (var f in new[] { path, path + "-wal", path + "-shm" })
                try { File.Delete(f); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task Concurrent_start_ups_write_the_waste_reasons_once()
    {
        // The tables are there, the reasons not yet: every start-up finds none.
        for (var round = 0; round < 10; round++)
        {
            using var app = new TestApp();
            using (var c = await app.Db.OpenAsync())
                await c.ExecuteAsync("DELETE FROM WasteReasons");
            using var together = new Barrier(6);
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Factory.StartNew(() =>
            {
                together.SignalAndWait();
                new Migrator(app.Db).MigrateAsync().GetAwaiter().GetResult();
            }, TaskCreationOptions.LongRunning)));
            using var read = await app.Db.OpenAsync();
            Assert.Equal(13, await read.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM WasteReasons"));
        }
    }

    // An older application started on a database already upgraded by a newer
    // version (a rollback after a deployment, a PC not updated yet) must not
    // run silently: it changes no table and says so. It still starts: a
    // refusal would turn the deployment rollback into an outage.
    [Fact]
    public async Task An_older_application_on_a_newer_database_changes_nothing_and_warns()
    {
        using var app = new TestApp();
        var newer = Migrator.CurrentVersion + 1;
        using (var c = await OpenAsync(app))
            await c.ExecuteAsync("INSERT INTO SchemaVersion (Version, AppliedAt) VALUES (@v, @at)", new { v = newer, at = DateTime.Now });

        var migrator = new Migrator(app.Db);
        Assert.Equal(0, await migrator.MigrateAsync());
        Assert.NotNull(migrator.Warning);
        Assert.Contains($"version {newer}", migrator.Warning);
        Assert.Contains($"version {Migrator.CurrentVersion}", migrator.Warning);

        using (var c = await OpenAsync(app))
            Assert.Equal(newer, await c.ExecuteScalarAsync<int>("SELECT MAX(Version) FROM SchemaVersion"));
    }

    [Fact]
    public async Task A_database_at_the_current_version_gives_no_warning()
    {
        using var app = new TestApp();
        var migrator = new Migrator(app.Db);
        await migrator.MigrateAsync();
        Assert.Null(migrator.Warning);
    }

    [Fact]
    public void Every_sql_server_batch_is_idempotent_or_guarded_where_it_creates_the_database_objects()
    {
        // The SQL Server scripts run inside one transaction per version: no
        // CREATE DATABASE / USE / GO-sensitive statements inside them.
        foreach (var (provider, _, name) in Scripts().Where(s => s.Provider == "SqlServer"))
        {
            var sql = Read(provider, name);
            Assert.DoesNotMatch(new Regex(@"\bCREATE\s+DATABASE\b|\bUSE\s+\w+|\bDROP\s+TABLE\b|\bTRUNCATE\b", RegexOptions.IgnoreCase), sql);
        }
    }

    // ---------- SQLite / SQL Server parity ----------

    private static string Read(string provider, string name)
    {
        var resource = typeof(Migrator).Assembly.GetManifestResourceNames().Single(n => n.EndsWith($".Migrations.{provider}.{name}.sql"));
        using var stream = typeof(Migrator).Assembly.GetManifestResourceStream(resource)!;
        return new StreamReader(stream).ReadToEnd();
    }

    private static readonly HashSet<string> ConstraintWords = new(StringComparer.OrdinalIgnoreCase) { "PRIMARY", "CONSTRAINT", "UNIQUE", "FOREIGN", "CHECK", "INDEX" };

    // Table -> columns, as the SQL Server scripts create them.
    private static Dictionary<string, HashSet<string>> SqlServerColumns()
    {
        var tables = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        var all = string.Join("\n", Scripts().Where(s => s.Provider == "SqlServer").OrderBy(s => s.Version).Select(s => Read(s.Provider, s.Name)));
        all = Regex.Replace(all, @"--[^\n]*", "");
        foreach (Match m in Regex.Matches(all, @"CREATE\s+TABLE\s+(?:dbo\.)?\[?(\w+)\]?\s*\(", RegexOptions.IgnoreCase))
        {
            var body = Balanced(all, m.Index + m.Length - 1);
            tables[m.Groups[1].Value] = SplitTop(body).Select(FirstWord).Where(w => w != null && !ConstraintWords.Contains(w)).Select(w => w!).ToHashSet(StringComparer.OrdinalIgnoreCase);
        }
        foreach (Match m in Regex.Matches(all, @"ALTER\s+TABLE\s+(?:dbo\.)?\[?(\w+)\]?\s+ADD\s+(.*?)(?:;|\n\s*GO\b|\n\s*\n)", RegexOptions.IgnoreCase | RegexOptions.Singleline))
            foreach (var w in SplitTop(m.Groups[2].Value).Select(FirstWord).Where(w => w != null && !ConstraintWords.Contains(w)))
                tables[m.Groups[1].Value].Add(w!);
        return tables;
    }

    private static string Balanced(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            if (text[i] == '(') depth++;
            else if (text[i] == ')' && --depth == 0)
                return text.Substring(open + 1, i - open - 1);
        }
        throw new InvalidOperationException("Unbalanced parentheses.");
    }

    private static IEnumerable<string> SplitTop(string body)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < body.Length; i++)
        {
            if (body[i] == '(') depth++;
            else if (body[i] == ')') depth--;
            else if (body[i] == ',' && depth == 0)
            {
                yield return body[start..i];
                start = i + 1;
            }
        }
        yield return body[start..];
    }

    private static string? FirstWord(string item)
    {
        var m = Regex.Match(item, @"^\s*\[?(\w+)\]?");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static async Task<SortedSet<string>> TablesAsync(IDbConnection c)
        => new((await c.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%'")), StringComparer.OrdinalIgnoreCase);

    [Fact]
    public async Task Sqlite_and_sql_server_have_the_same_tables_and_columns()
    {
        using var app = new TestApp();
        using var c = await OpenAsync(app);
        var server = SqlServerColumns();
        var sqlite = await TablesAsync(c);
        sqlite.Remove("SchemaVersion");
        Assert.Equal(sqlite, new SortedSet<string>(server.Keys, StringComparer.OrdinalIgnoreCase));
        foreach (var table in sqlite)
        {
            var columns = (await c.QueryAsync<string>($"SELECT name FROM pragma_table_info('{table}')")).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert.True(columns.SetEquals(server[table]),
                $"{table}: only in SQLite [{string.Join(", ", columns.Except(server[table], StringComparer.OrdinalIgnoreCase))}], " +
                $"only in SQL Server [{string.Join(", ", server[table].Except(columns, StringComparer.OrdinalIgnoreCase))}]");
        }
    }

    [Fact]
    public async Task Sqlite_and_sql_server_have_the_same_indexes()
    {
        using var app = new TestApp();
        using var c = await OpenAsync(app);
        var sqlite = (await c.QueryAsync<string>("SELECT name FROM sqlite_master WHERE type = 'index' AND name NOT LIKE 'sqlite_%'")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var server = string.Join("\n", Scripts().Where(s => s.Provider == "SqlServer").Select(s => Read(s.Provider, s.Name)));
        var serverIndexes = Regex.Matches(server, @"CREATE\s+(?:UNIQUE\s+)?(?:NONCLUSTERED\s+)?INDEX\s+\[?(\w+)\]?", RegexOptions.IgnoreCase).Select(m => m.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.True(sqlite.SetEquals(serverIndexes), $"SQLite: {string.Join(",", sqlite.Order())} / SQL Server: {string.Join(",", serverIndexes.Order())}");
    }

    [Fact]
    public void Sql_server_logins_are_unique_without_regard_to_case()
    {
        var initial = Read("SqlServer", Scripts().Single(s => s.Provider == "SqlServer" && s.Version == 1).Name);
        var users = Balanced(initial, initial.IndexOf('(', Regex.Match(initial, @"CREATE\s+TABLE\s+(dbo\.)?Users", RegexOptions.IgnoreCase).Index));
        var login = SplitTop(users).Single(l => FirstWord(l) == "Login");
        Assert.Matches(new Regex("UNIQUE", RegexOptions.IgnoreCase), login);
        // A case-sensitive collation would let "Admin" and "admin" coexist.
        Assert.DoesNotMatch(new Regex(@"COLLATE\s+\w*_CS_", RegexOptions.IgnoreCase), login);
    }

    // ---------- constraints ----------

    [Fact]
    public async Task Connections_enforce_foreign_keys_and_use_the_write_ahead_log()
    {
        using var app = new TestApp();
        using var c = await OpenAsync(app);
        Assert.Equal(1L, await c.ExecuteScalarAsync<long>("PRAGMA foreign_keys"));
        Assert.Equal("wal", await c.ExecuteScalarAsync<string>("PRAGMA journal_mode"));
        Assert.Equal("ok", await c.ExecuteScalarAsync<string>("PRAGMA integrity_check"));
    }

    [Fact]
    public async Task The_database_refuses_a_second_account_with_the_same_login_in_another_case()
    {
        using var app = new TestApp();
        await app.SetupAdminAsync();
        using var c = await OpenAsync(app);
        var error = await Assert.ThrowsAsync<SqliteException>(() => c.ExecuteAsync(
            "INSERT INTO Users (Login, DisplayName, PasswordHash, CreatedAt, UpdatedAt) VALUES ('ADMIN', 'x', 'x', @now, @now)", new { now = DateTime.Now }));
        Assert.Equal(19, error.SqliteErrorCode); // SQLITE_CONSTRAINT
    }

    [Fact]
    public async Task A_role_assignment_must_name_an_existing_user_and_role()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        using var c = await OpenAsync(app);
        await Assert.ThrowsAsync<SqliteException>(() => c.ExecuteAsync("INSERT INTO UserRoles (UserId, RoleId) VALUES (@u, 9999)", new { u = admin.User.Id }));
        await Assert.ThrowsAsync<SqliteException>(() => c.ExecuteAsync("INSERT INTO UserRoles (UserId, RoleId) VALUES (9999, @r)", new { r = admin.Grants[0].Role.Id }));
        await Assert.ThrowsAsync<SqliteException>(() => c.ExecuteAsync("INSERT INTO RoleGrants (RoleId, Permission) VALUES (9999, 'x:voir')"));
    }

    [Fact]
    public async Task A_role_held_by_someone_cannot_be_deleted_even_directly_in_the_database()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        await app.UserAsync(admin, "chef.b", "chef-equipe");
        var chef = await app.RoleAsync("chef-equipe");
        using var c = await OpenAsync(app);
        await Assert.ThrowsAsync<SqliteException>(() => c.ExecuteAsync("DELETE FROM Roles WHERE Id = @id", new { id = chef.Id }));
        // The store's own delete refuses the system role whatever the caller.
        await app.Roles.DeleteAsync(admin.Grants[0].Role.Id);
        Assert.NotNull(await app.Roles.GetAsync(admin.Grants[0].Role.Id));
    }

    [Fact]
    public async Task Deleting_a_role_removes_its_grants_and_its_delegations()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.RoleAsync("chef-equipe");
        await app.Admin.DeleteRoleAsync(admin, chef.Id);
        using var c = await OpenAsync(app);
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM RoleGrants WHERE RoleId = @id", new { id = chef.Id }));
        Assert.Equal(0, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM RoleAssignables WHERE RoleId = @id OR AssignableRoleId = @id", new { id = chef.Id }));
        Assert.DoesNotContain(chef.Id, (await app.RoleAsync("resp-production")).AssignableRoleIds);
        Assert.Empty(await c.QueryAsync("PRAGMA foreign_key_check"));
    }

    [Fact]
    public async Task A_full_workload_leaves_no_orphan_row_and_a_sound_file()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var chef = await app.UserAsync(admin, "chef.b", "chef-equipe");
        var op = await app.UserAsync(admin, "op.b", "operateur");
        var draft = new WasteDraft(WasteKind.Emballage, new DateTime(2026, 11, 17), 1, "PC01", null, 4, WasteUnits.Kg, "Réglage machine", "");
        var entry = await app.WasteService.AddAsync(op, draft);
        await app.WasteService.ValidateAsync(chef, entry.Id, 1);
        await app.Admin.CreatePlatformAsync(admin, new PlatformChange("Ligne PC", "", true, new[] { new PlatformMachine("PC01", Sectors.PateCourte) }));
        await app.Admin.UpdateUserAsync(admin, op.User.Id, new UserDraft("op.b", "Opérateur", op.User.Assignments, IsActive: false));

        using var c = await OpenAsync(app);
        Assert.Empty(await c.QueryAsync("PRAGMA foreign_key_check"));
        Assert.Equal("ok", await c.ExecuteScalarAsync<string>("PRAGMA integrity_check"));
    }

    // ---------- stores and hostile input ----------

    [Theory]
    [InlineData("'; DROP TABLE AuditLog; --")]
    [InlineData("\" OR 1=1 --")]
    [InlineData("Robert'); DELETE FROM Users;--")]
    [InlineData("<script>alert('x')</script>")]
    [InlineData("مرحبا · 你好 · Ünïcödé · 😀")]
    [InlineData("line1\nline2\ttab\0nul")]
    public async Task Text_is_stored_and_read_back_exactly_never_executed(string text)
    {
        using var app = new TestApp();
        await app.Audit.WriteAsync(new AuditEntry { At = app.Clock.Now, UserLogin = text, Module = "test", Action = "x", Target = text, Details = text, NewValue = text, Workstation = text });
        var read = Assert.Single(await app.Audit.QueryAsync(new AuditQuery(DateTime.MinValue, DateTime.MaxValue, UserLogin: text)));
        Assert.Equal(text, read.Target);
        Assert.Equal(text, read.Details);
        Assert.Equal(text, read.NewValue);
        using var c = await OpenAsync(app);
        Assert.Contains("AuditLog", await TablesAsync(c));
        Assert.Contains("Users", await TablesAsync(c));
    }

    [Fact]
    public async Task Very_long_texts_are_kept_whole()
    {
        using var app = new TestApp();
        var text = string.Concat(Enumerable.Repeat("Pâte courte — ", 20_000));
        await app.Audit.WriteAsync(new AuditEntry { At = app.Clock.Now, UserLogin = "u", Module = "m", Action = "a", OldValue = text, NewValue = text });
        var read = Assert.Single(await app.AuditAsync());
        Assert.Equal(text.Length, read.NewValue!.Length);
        Assert.Equal(text, read.OldValue);
    }

    // « Voir l'historique »: found in the database, however many events came since.
    [Fact]
    public async Task The_history_of_one_object_is_not_hidden_by_later_events()
    {
        using var app = new TestApp();
        var t0 = new DateTime(2026, 11, 1, 8, 0, 0);
        await app.Audit.WriteAsync(new AuditEntry { At = t0, UserLogin = "u", Module = "m", Action = "first", Target = "Ligne PC1" });
        for (var i = 1; i <= 20; i++)
            await app.Audit.WriteAsync(new AuditEntry { At = t0.AddMinutes(i), UserLogin = "u", Module = "m", Action = "later", Target = "Ligne PC10" });
        var history = await app.Audit.QueryAsync(new AuditQuery(DateTime.MinValue, DateTime.MaxValue, Limit: 5, Target: "Ligne PC1"));
        Assert.Equal("first", Assert.Single(history).Action);
    }

    [Fact]
    public async Task Audit_query_filters_orders_and_limits()
    {
        using var app = new TestApp();
        var t0 = new DateTime(2026, 11, 1, 8, 0, 0);
        for (var i = 0; i < 30; i++)
            await app.Audit.WriteAsync(new AuditEntry { At = t0.AddMinutes(i), UserLogin = i % 2 == 0 ? "even" : "odd", Module = i % 3 == 0 ? "m3" : "mx", Action = $"a{i}" });

        var limited = await app.Audit.QueryAsync(new AuditQuery(DateTime.MinValue, DateTime.MaxValue, Limit: 5));
        Assert.Equal(new[] { "a29", "a28", "a27", "a26", "a25" }, limited.Select(e => e.Action));

        var even = await app.Audit.QueryAsync(new AuditQuery(DateTime.MinValue, DateTime.MaxValue, UserLogin: "even"));
        Assert.Equal(15, even.Count);
        Assert.All(even, e => Assert.Equal("even", e.UserLogin));

        var both = await app.Audit.QueryAsync(new AuditQuery(DateTime.MinValue, DateTime.MaxValue, UserLogin: "even", Module: "m3"));
        Assert.Equal(5, both.Count);

        // [From, To): the upper bound is excluded.
        var window = await app.Audit.QueryAsync(new AuditQuery(t0.AddMinutes(10), t0.AddMinutes(20)));
        Assert.Equal(10, window.Count);
        Assert.Equal("a19", window[0].Action);
        Assert.Equal("a10", window[^1].Action);

        // A login filter is a value, never a pattern.
        Assert.Empty(await app.Audit.QueryAsync(new AuditQuery(DateTime.MinValue, DateTime.MaxValue, UserLogin: "%")));
        Assert.Empty(await app.Audit.QueryAsync(new AuditQuery(DateTime.MinValue, DateTime.MaxValue, UserLogin: "' OR '1'='1")));
    }

    [Fact]
    public async Task Dates_keep_their_second_and_null_dates_stay_null()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var stored = (await app.Users.GetAsync(admin.User.Id))!;
        Assert.Equal(app.Clock.Now, stored.CreatedAt);
        Assert.Null(stored.LockedUntil);
        stored.LockedUntil = new DateTime(2026, 11, 17, 10, 14, 59);
        await app.Users.UpdateAsync(stored);
        Assert.Equal(new DateTime(2026, 11, 17, 10, 14, 59), (await app.Users.GetAsync(admin.User.Id))!.LockedUntil);
        stored.LockedUntil = DataScope.Forever;
        await app.Users.UpdateAsync(stored);
        Assert.Equal(DataScope.Forever, (await app.Users.GetAsync(admin.User.Id))!.LockedUntil);
    }

    [Fact]
    public async Task Settings_are_stored_as_json_and_replaced_not_duplicated()
    {
        using var app = new TestApp();
        await app.Settings.SetAsync("test.key'; --", new SecurityPolicy { MinPasswordLength = 12 }, "admin");
        await app.Settings.SetAsync("test.key'; --", new SecurityPolicy { MinPasswordLength = 13 }, "admin");
        Assert.Equal(13, (await app.Settings.GetAsync<SecurityPolicy>("test.key'; --"))!.MinPasswordLength);
        Assert.Null(await app.Settings.GetAsync<SecurityPolicy>("absent"));
        using var c = await OpenAsync(app);
        Assert.Equal(1, await c.ExecuteScalarAsync<long>("SELECT COUNT(*) FROM AppSettings WHERE Key = @k", new { k = "test.key'; --" }));
    }

    [Fact]
    public async Task Role_assignments_round_trip_with_scope_dates_and_platforms()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var platform = await app.Admin.CreatePlatformAsync(admin, new PlatformChange("Ligne PC", "", true, new[] { new PlatformMachine("PC01", Sectors.PateCourte) }));
        var chef = await app.RoleAsync("chef-equipe");
        var scope = new DataScope(new[] { Sectors.PateCourte }, "Equipe A", new[] { "PC01" }, new[] { platform });
        var from = new DateTime(2026, 11, 1);
        var to = new DateTime(2026, 12, 31);
        await app.Admin.CreateUserAsync(admin, new UserDraft("chef.pc", "Chef PC", new[] { TestApp.As(chef, scope, from, to) }));

        var a = (await app.Users.GetByLoginAsync("chef.pc"))!.Assignments.Single();
        Assert.Equal(chef.Id, a.RoleId);
        Assert.Equal(new[] { Sectors.PateCourte }, a.Scope.Sectors);
        Assert.Equal("Equipe A", a.Scope.Team);
        Assert.Equal(new[] { "PC01" }, a.Scope.Machines);
        Assert.Equal(platform.Id, a.Scope.Platforms.Single().Id);
        Assert.Equal(from, a.ValidFrom);
        Assert.Equal(to, a.ValidTo);
    }

    // ---------- concurrency ----------

    [Fact]
    public async Task Two_validators_on_the_same_version_one_wins_the_other_is_told()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var op = await app.UserAsync(admin, "op.b", "operateur");
        var chef1 = await app.UserAsync(admin, "chef.b1", "chef-equipe");
        var chef2 = await app.UserAsync(admin, "chef.b2", "chef-equipe");
        var entry = await app.WasteService.AddAsync(op,
            new WasteDraft(WasteKind.Emballage, new DateTime(2026, 11, 17), 1, "PC01", null, 4, WasteUnits.Kg, "Réglage machine", ""));

        // One validates, the other sends back, both on version 1.
        await app.WasteService.ValidateAsync(chef1, entry.Id, 1);
        var error = await Assert.ThrowsAsync<RuleViolationException>(() => app.WasteService.ReturnAsync(chef2, entry.Id, 1, "Mauvaise quantité"));
        Assert.Contains("modifiée entre-temps", error.Message);
        var stored = (await app.Waste.GetAsync(entry.Id))!;
        Assert.Equal(WasteStatus.Validee, stored.Status);
        Assert.Equal(2, stored.Version);
        Assert.Equal(2, (await app.Waste.ListRevisionsAsync(entry.Id)).Count);
    }

    [Fact]
    public async Task Simultaneous_updates_of_one_entry_never_lose_a_version()
    {
        using var app = new TestApp();
        var admin = await app.SetupAdminAsync();
        var op = await app.UserAsync(admin, "op.b", "operateur");
        var entry = await app.WasteService.AddAsync(op,
            new WasteDraft(WasteKind.Emballage, new DateTime(2026, 11, 17), 1, "PC01", null, 4, WasteUnits.Kg, "Réglage machine", ""));

        var outcomes = await Task.WhenAll(Enumerable.Range(1, 6).Select(i => Task.Run(async () =>
        {
            try
            {
                await app.WasteService.UpdateAsync(op, entry.Id, 1,
                    new WasteDraft(WasteKind.Emballage, new DateTime(2026, 11, 17), 1, "PC01", null, 4 + i, WasteUnits.Kg, "Réglage machine", ""), null);
                return true;
            }
            catch (RuleViolationException) { return false; }
            catch (SqliteException) { return false; }
        })));

        Assert.Equal(1, outcomes.Count(o => o));
        var stored = (await app.Waste.GetAsync(entry.Id))!;
        Assert.Equal(2, stored.Version);
        Assert.Equal(2, (await app.Waste.ListRevisionsAsync(entry.Id)).Count);
    }

    [Fact]
    public async Task Many_writers_at_once_are_all_stored()
    {
        using var app = new TestApp();
        await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() =>
            app.Audit.WriteAsync(new AuditEntry { At = app.Clock.Now, UserLogin = $"u{i}", Module = "m", Action = "a" }))));
        Assert.Equal(40, (await app.AuditAsync()).Select(e => e.UserLogin).Distinct().Count());
    }

    // ---------- plant database and scripts in the repository ----------

    [Fact]
    public void The_committed_development_database_is_sound()
    {
        var path = Path.Combine(Root, "database", "spiga_dashboards.db");
        Assert.True(File.Exists(path), path);
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        c.Open();
        Assert.Equal("ok", c.ExecuteScalar<string>("PRAGMA quick_check"));
        var tables = c.Query<string>("SELECT name FROM sqlite_master WHERE type = 'table'").ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var t in new[] { "Machines", "Products", "produzione" })
            Assert.Contains(t, tables);
        Assert.True(c.ExecuteScalar<long>("SELECT COUNT(*) FROM Machines") > 0);
        // Machine ids are unique and every machine has a known sector.
        var machines = c.Query<(string Id, string Sector)>("SELECT MachineId, Sector FROM Machines").ToList();
        Assert.Equal(machines.Count, machines.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.All(machines, m => Assert.Contains(m.Sector, Sectors.All));
    }

    [Fact]
    public void The_production_snapshots_of_the_development_database_are_coherent()
    {
        var path = Path.Combine(Root, "database", "spiga_dashboards.db");
        using var c = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly }.ToString());
        c.Open();
        var columns = c.Query<string>("SELECT name FROM pragma_table_info('produzione')").ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var col in new[] { "ID_produzione", "numero_linea", "tempo_inizio", "totale_confezioni", "confezioni_ok" })
            Assert.Contains(col, columns);
        // Counters are never negative and the parts never exceed the total.
        Assert.Equal(0, c.ExecuteScalar<long>("SELECT COUNT(*) FROM produzione WHERE totale_confezioni < 0 OR confezioni_ok < 0"));
        Assert.Equal(0, c.ExecuteScalar<long>(
            "SELECT COUNT(*) FROM produzione WHERE confezioni_ok + confezioni_sotto_toll + confezioni_sopra_toll > totale_confezioni + COALESCE(confezioni_indeterminate, 0) + 1"));
    }

    [Fact]
    public void The_it_script_gives_the_pcs_read_and_write_only()
    {
        var sql = File.ReadAllText(Path.Combine(Root, "database", "spiga_suivi.sql"));
        Assert.Contains("ALTER ROLE db_datareader ADD MEMBER", sql);
        Assert.Contains("ALTER ROLE db_datawriter ADD MEMBER", sql);
        Assert.Contains("ALTER ROLE db_ddladmin DROP MEMBER", sql);
        Assert.DoesNotMatch(new Regex(@"ALTER\s+ROLE\s+(db_owner|db_ddladmin|db_securityadmin)\s+ADD", RegexOptions.IgnoreCase), sql);
        Assert.DoesNotMatch(new Regex(@"sp_addsrvrolemember|ALTER\s+SERVER\s+ROLE|GRANT\s+CONTROL", RegexOptions.IgnoreCase), sql);
        // No password in the script.
        Assert.DoesNotMatch(new Regex(@"PASSWORD\s*=", RegexOptions.IgnoreCase), sql);
    }

    [Fact]
    public void The_stats_compatibility_script_never_changes_the_stiavelli_tables()
    {
        var sql = File.ReadAllText(Path.Combine(Root, "database", "stiavelli_compat.sql"));
        var code = Regex.Replace(Regex.Replace(sql, @"/\*.*?\*/", "", RegexOptions.Singleline), @"--[^\n]*", "");
        Assert.DoesNotMatch(new Regex(@"\b(DROP|TRUNCATE|DELETE\s+FROM|UPDATE)\s+(dbo\.)?(produzione|lotto)\b", RegexOptions.IgnoreCase), code);
        Assert.DoesNotMatch(new Regex(@"ALTER\s+TABLE\s+(dbo\.)?(produzione|lotto)\b", RegexOptions.IgnoreCase), code);
    }

    [Fact]
    public void Configuration_files_carry_no_connection_secret()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Root, "src"), "appsettings*.json", SearchOption.AllDirectories)
                     .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}")))
        {
            var text = File.ReadAllText(file);
            Assert.DoesNotMatch(new Regex(@"(Password|Pwd)\s*=\s*[^;""]+", RegexOptions.IgnoreCase), text);
        }
    }
}
