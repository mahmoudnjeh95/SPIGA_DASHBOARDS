using System.Data;
using System.Data.Common;
using System.Globalization;
using Dapper;
using Microsoft.Data.SqlClient;
using SpigaDashboards.App.Models;

namespace SpigaDashboards.App.Data;

// Keeps a local copy (stats_live, tools\stats-live) of the four tables of
// stats the screens read, a few seconds behind the Stiavelli PC, where
// nothing is changed: only SELECT, by its two indexes (line + tempo_fine,
// ora_fine), never by progressivo, which has none.
//
//  every pass     the rows since the last one copied, less an overlap;
//  now and then   the last days compared day by day, and the days that differ
//                 read again: rows written late, corrected or removed; the
//                 lots of these days are all read again;
//  once a day     the same over the whole history.
//
// Each change is one transaction: a screen never sees half of it. A day the
// source no longer has at all is kept (KeepAfter): the copy may outlive a purge.
public sealed class StatsLiveCopy(IDbConnectionFactory source, IDbConnectionFactory copy, StatsLiveStatus status, TimeProvider clock)
{
    private sealed record Table(string Name, string Time, string[] Columns, string[] Sums, TimeSpan Overlap)
    {
        public string Key => Columns[0];
        public string List => string.Join(", ", Columns);
    }

    // Sums: only columns the source's index holds, so comparing never reads the table.
    private static readonly Table Snapshots = new("produzione", "tempo_fine",
        new[]
        {
            "progressivo", "ID_produzione", "numero_linea", "tempo_inizio", "tempo_fine", "terminata", "codice_articolo", "operatore", "turno",
            "linea_produzione", "peso_netto_impostato", "peso_max_registrato", "peso_min_registrato", "totale_confezioni", "confezioni_sotto_toll",
            "confezioni_ok", "confezioni_sopra_toll", "confezioni_indeterminate", "media_totale", "deviazione_std", "espulsi_metal",
        },
        new[]
        {
            "progressivo", "peso_netto_impostato", "totale_confezioni", "confezioni_sotto_toll", "confezioni_ok", "confezioni_sopra_toll",
            "confezioni_indeterminate", "media_totale", "espulsi_metal",
        }, TimeSpan.FromMinutes(15));

    private static readonly Table Lots = new("lotto", "ora_fine",
        new[]
        {
            "ID_lotto", "ID_produzione", "ora_inizio", "ora_fine", "progressivo_lotto", "dimensione", "soglia_TU1", "campioni_controllo_toll",
            "campioni_controllo_media", "conf_minori_TU1", "deviazione_std", "media_effettiva", "media_corretta", "lotto_conforme",
            "flag_media_corretta", "flag_non_conformita", "completo",
        },
        new[] { "dimensione", "media_effettiva" }, TimeSpan.FromHours(6));

    private static readonly (string Name, string Columns)[] References =
    {
        ("Machines", "MachineId, MachineName, MachineType, Sector, IPAddress, IsActive"),
        ("Products", "ProductId, Code, ProductName, TargetWeightGrams, PackagingSize, NominalRatePerMinute"),
    };

    private static readonly DateTime Beginning = new(1900, 1, 1);
    private static readonly TimeSpan RecentDays = TimeSpan.FromDays(2);
    private static readonly TimeSpan CompareEvery = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan KeepAfter = TimeSpan.FromDays(7);

    // The whole history is compared at night, or as soon as possible after a
    // day without it.
    private const int NightHour = 3;

    // Reading everything again costs less than this many days one by one.
    private const int MaxRepairs = 400;

    private long? _comparedAt;

    // Never throws, except when cancelled: the outcome is in the status.
    // False: the first copy was begun and failed, the next pass begins it again.
    public async Task<bool> PassAsync(CancellationToken cancel = default)
    {
        await OffUiThread.Switch();
        var (ready, loading) = (false, false);
        try
        {
            await using var to = await OpenAsync(copy, cancel);
            // Two copies of the site during a recycle: one copies, the other
            // waits for its turn and reads the original meanwhile.
            if (!await LockAsync(to))
            {
                status.Failed(false, false, "copie déjà en cours par un autre processus");
                return true;
            }
            ready = await to.ExecuteScalarAsync<int?>("SELECT Ready FROM CopyInfo WHERE Id = 1") == 1;
            await using var from = await OpenAsync(source, cancel);
            var now = await ClockAsync(from, source.Provider);
            var gap = now - await ClockAsync(to, copy.Provider);

            if (!ready)
            {
                loading = true;
                await LoadAllAsync(from, to, cancel);
            }
            await CopyReferencesAsync(from, to);
            var lines = (await to.QueryAsync<string>("SELECT MachineId FROM Machines ORDER BY MachineId")).ToList();
            await CopyRecentAsync(from, to, lines, now, cancel);

            // The current minute may still be moving on one side.
            var until = now.AddMinutes(-1);
            var lastFull = await to.ExecuteScalarAsync<DateTime?>("SELECT FullCompareAt FROM CopyInfo WHERE Id = 1");
            if (!ready || lastFull == null || now - lastFull > TimeSpan.FromHours(26) || (now.Hour == NightHour && now - lastFull > TimeSpan.FromHours(2)))
            {
                await CompareAsync(from, to, lines, Beginning, until, now, cancel);
                await to.ExecuteAsync("UPDATE CopyInfo SET FullCompareAt = @now WHERE Id = 1", new { now });
                _comparedAt = clock.GetTimestamp();
            }
            else if (_comparedAt is not { } at || clock.GetElapsedTime(at) >= CompareEvery)
            {
                await CompareAsync(from, to, lines, now.Date - RecentDays, until, now, cancel);
                // The collectors change their lots in place, even the start of
                // a closed one, which no sum shows: all of them again (a few
                // thousand). Snapshots are never changed once written.
                await ReplaceAsync(to, new[] { await ReadAsync(from, Lots, null, now.Date - RecentDays, null, cancel) }, cancel);
                _comparedAt = clock.GetTimestamp();
            }
            await to.ExecuteAsync("UPDATE CopyInfo SET Ready = 1, CopiedAt = @now WHERE Id = 1", new { now });
            status.Copied(gap);
            return true;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            status.Failed(ready, ready && !await AnswersAsync(source, cancel), ex.Message);
            return !loading;
        }
    }

    // ---- first copy ----

    // One read of each table from end to end. Until it is finished CopyInfo
    // says not ready: interrupted, it starts again from nothing.
    private async Task LoadAllAsync(DbConnection from, DbConnection to, CancellationToken cancel)
    {
        foreach (var table in new[] { Snapshots, Lots })
        {
            await EmptyAsync(to, table.Name);
            await using var command = from.CreateCommand();
            command.CommandText = $"SELECT {table.List} FROM {table.Name}";
            command.CommandTimeout = LongTimeout;
            await using var reader = await command.ExecuteReaderAsync(cancel);
            await InsertAsync(to, null, table.Name, table.Columns, reader, cancel);
        }
    }

    private const int LongTimeout = 900;

    // By slices: one DELETE of the whole table would fill the log.
    private async Task EmptyAsync(DbConnection to, string table)
    {
        if (copy.Provider != DatabaseProvider.SqlServer)
        {
            await to.ExecuteAsync($"DELETE FROM {table}");
            return;
        }
        while (await to.ExecuteAsync($"DELETE TOP (20000) FROM {table}", commandTimeout: LongTimeout) > 0)
        {
        }
    }

    // ---- every pass ----

    private async Task CopyReferencesAsync(DbConnection from, DbConnection to)
    {
        foreach (var (name, columns) in References)
        {
            var sql = $"SELECT {columns} FROM {name}";
            var theirs = await RowsAsync(from, sql, null);
            // An empty list of machines is a broken source, not a plant without machines.
            if (theirs.Rows.Count == 0 && name == "Machines")
                throw new InvalidOperationException("la table Machines de stats est vide");
            if (Text(theirs) == Text(await RowsAsync(to, sql, null)))
                continue;
            await using var transaction = await to.BeginTransactionAsync();
            await to.ExecuteAsync($"DELETE FROM {name}", transaction: transaction);
            await using (var reader = theirs.CreateDataReader())
                await InsertAsync(to, transaction, name, columns.Split(", "), reader, default);
            await transaction.CommitAsync();
        }
    }

    private static string Text(DataTable rows) => string.Join("\n", rows.Rows.Cast<DataRow>()
        .Select(r => string.Join("\t", r.ItemArray.Select(v => Convert.ToString(v, CultureInfo.InvariantCulture))))
        .Order(StringComparer.Ordinal));

    private async Task CopyRecentAsync(DbConnection from, DbConnection to, IReadOnlyList<string> lines, DateTime now, CancellationToken cancel)
    {
        var slices = new List<Slice>();
        foreach (var line in lines)
            slices.Add(await RecentAsync(from, to, Snapshots, line, now, cancel));
        slices.Add(await RecentAsync(from, to, Lots, null, now, cancel));
        await ReplaceAsync(to, slices, cancel);
    }

    private async Task<Slice> RecentAsync(DbConnection from, DbConnection to, Table table, string? line, DateTime now, CancellationToken cancel)
    {
        // Not after now: one row dated in the future would hide all the next ones.
        var last = await to.ExecuteScalarAsync<DateTime?>(
            $"SELECT MAX({table.Time}) FROM {table.Name} WHERE {Of(line)}{table.Time} <= @now", new { line = Line(line), now });
        // Nothing yet (a line just added to Machines): its whole history.
        return await ReadAsync(from, table, line, last is { } t ? t - table.Overlap : Beginning, null, cancel);
    }

    private sealed record Slice(Table Table, string? Line, DateTime From, DateTime? Until, DataTable Rows);

    private static async Task<Slice> ReadAsync(DbConnection from, Table table, string? line, DateTime start, DateTime? until, CancellationToken cancel)
        => new(table, line, start, until, await RowsAsync(from,
            $"SELECT {table.List} FROM {table.Name} WHERE {Of(line)}{table.Time} >= @start" + (until == null ? "" : $" AND {table.Time} < @until"),
            new { line = Line(line), start, until }, cancel));

    // The slices as the source has them, instead of what the copy had there.
    private async Task ReplaceAsync(DbConnection to, IReadOnlyList<Slice> slices, CancellationToken cancel)
    {
        await using var transaction = await to.BeginTransactionAsync(cancel);
        foreach (var (table, line, start, until, rows) in slices)
        {
            await to.ExecuteAsync(
                $"DELETE FROM {table.Name} WHERE {Of(line)}{table.Time} >= @start" + (until == null ? "" : $" AND {table.Time} < @until"),
                new { line = Line(line), start, until }, transaction, LongTimeout);
            // A row whose time was changed is still in the copy at its old time.
            foreach (var ids in rows.Rows.Cast<DataRow>().Select(r => Convert.ToInt64(r[0])).Chunk(1000))
                await to.ExecuteAsync($"DELETE FROM {table.Name} WHERE {table.Key} IN @ids", new { ids }, transaction);
            if (rows.Rows.Count == 0)
                continue;
            await using var reader = rows.CreateDataReader();
            await InsertAsync(to, transaction, table.Name, table.Columns, reader, cancel);
        }
        await transaction.CommitAsync(cancel);
    }

    // ---- comparison ----

    private sealed record Difference(Table Table, string? Line, DateTime Day);

    private async Task CompareAsync(DbConnection from, DbConnection to, IReadOnlyList<string> lines, DateTime start, DateTime until, DateTime now, CancellationToken cancel)
    {
        var (days, kept, sourceRows) = (0, 0, 0L);
        var different = new List<Difference>();
        foreach (var (table, line) in lines.Select(l => (Snapshots, (string?)l)).Append((Lots, null)))
        {
            cancel.ThrowIfCancellationRequested();
            var theirs = await DaysAsync(from, source.Provider, table, line, start, until);
            var ours = await DaysAsync(to, copy.Provider, table, line, start, until);
            days += theirs.Count;
            sourceRows += theirs.Values.Sum(d => d.Count);
            foreach (var day in theirs.Keys.Union(ours.Keys))
            {
                if (theirs.TryGetValue(day, out var a) && ours.TryGetValue(day, out var b) && a.Sums == b.Sums)
                    continue;
                if (!theirs.ContainsKey(day) && day < now.Date - KeepAfter)
                    kept++;
                else
                    different.Add(new(table, line, day));
            }
        }

        // Too many: the copy is not a copy of this database any more.
        if (different.Count > MaxRepairs)
        {
            await to.ExecuteAsync("UPDATE CopyInfo SET Ready = 0 WHERE Id = 1");
            throw new InvalidOperationException($"{different.Count} jours différents : la copie est refaite en entier");
        }
        foreach (var (table, line, day) in different)
            await ReplaceAsync(to, new[] { await ReadAsync(from, table, line, day, day.AddDays(1), cancel) }, cancel);

        // Kept for the trial: how often the copy had to be corrected.
        await to.ExecuteAsync(
            @"INSERT INTO CopyChecks (At, FromDay, Days, SourceRows, Differences, KeptDays, Detail)
              VALUES (@now, @start, @days, @sourceRows, @differences, @kept, @detail)",
            new
            {
                now, start, days, sourceRows, differences = different.Count, kept,
                detail = string.Join(", ", different.Take(20).Select(d => $"{d.Table.Name} {d.Line} {d.Day:yyyy-MM-dd}")),
            });
        await to.ExecuteAsync("DELETE FROM CopyChecks WHERE At < @old", new { old = now.AddDays(-90) });
    }

    // Row count and sums of each day.
    private static async Task<Dictionary<DateTime, (long Count, string Sums)>> DaysAsync(
        DbConnection connection, DatabaseProvider provider, Table table, string? line, DateTime start, DateTime until)
    {
        var day = provider == DatabaseProvider.SqlServer ? $"CONVERT(date, {table.Time})" : $"date({table.Time})";
        var rows = await RowsAsync(connection,
            $@"SELECT {day} AS Day, COUNT(*) AS Count, {string.Join(", ", table.Sums.Select(c => $"SUM(CAST({c} AS {(provider == DatabaseProvider.SqlServer ? "decimal(38, 1)" : "REAL")}))"))}
               FROM {table.Name} WHERE {Of(line)}{table.Time} >= @start AND {table.Time} < @until GROUP BY {day}",
            new { line = Line(line), start, until });
        return rows.Rows.Cast<DataRow>().ToDictionary(
            r => Convert.ToDateTime(r[0], CultureInfo.InvariantCulture),
            r => (Convert.ToInt64(r[1]), string.Join("|", r.ItemArray.Skip(1).Select(v => v is null or DBNull ? "" : Convert.ToDecimal(v).ToString("0.0", CultureInfo.InvariantCulture)))));
    }

    // ---- SQL ----

    private static string Of(string? line) => line == null ? "" : "numero_linea = @line AND ";

    // As the column is (char): a national string would not use its index.
    private static DbString? Line(string? line) => line == null ? null : new DbString { Value = line, IsAnsi = true, Length = 10 };

    private static async Task<DbConnection> OpenAsync(IDbConnectionFactory factory, CancellationToken cancel)
    {
        var connection = (DbConnection)factory.CreateConnection();
        try
        {
            await connection.OpenAsync(cancel);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    private static async Task<bool> AnswersAsync(IDbConnectionFactory factory, CancellationToken cancel)
    {
        try
        {
            await using var connection = await OpenAsync(factory, cancel);
            await connection.ExecuteScalarAsync("SELECT 1");
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    // Released with the connection.
    private async Task<bool> LockAsync(DbConnection to)
        => copy.Provider != DatabaseProvider.SqlServer || await to.ExecuteScalarAsync<int>(
            "DECLARE @r int; EXEC @r = sp_getapplock 'stats_live', 'Exclusive', 'Session', 0; SELECT @r") >= 0;

    private static async Task<DateTime> ClockAsync(DbConnection connection, DatabaseProvider provider)
        => Convert.ToDateTime(await connection.ExecuteScalarAsync(
            provider == DatabaseProvider.SqlServer ? "SELECT GETDATE()" : "SELECT datetime('now', 'localtime')"), CultureInfo.InvariantCulture);

    private static async Task<DataTable> RowsAsync(DbConnection connection, string sql, object? args, CancellationToken cancel = default)
    {
        await using var reader = await connection.ExecuteReaderAsync(new CommandDefinition(sql, args, commandTimeout: LongTimeout, cancellationToken: cancel));
        var table = new DataTable();
        for (var i = 0; i < reader.FieldCount; i++)
            // SQLite types each value, not the column.
            table.Columns.Add("c" + i, connection is SqlConnection ? reader.GetFieldType(i) : typeof(object));
        var values = new object[reader.FieldCount];
        while (await reader.ReadAsync(cancel))
        {
            reader.GetValues(values);
            table.Rows.Add(values);
        }
        return table;
    }

    private static async Task InsertAsync(DbConnection to, DbTransaction? transaction, string table, string[] columns, DbDataReader rows, CancellationToken cancel)
    {
        if (to is SqlConnection sql)
        {
            using var bulk = new SqlBulkCopy(sql, SqlBulkCopyOptions.Default, (SqlTransaction?)transaction)
            {
                DestinationTableName = table, BatchSize = transaction == null ? 10000 : 0, BulkCopyTimeout = LongTimeout, EnableStreaming = true,
            };
            for (var i = 0; i < columns.Length; i++)
                bulk.ColumnMappings.Add(i, columns[i]);
            await bulk.WriteToServerAsync(rows, cancel);
            return;
        }
        // SQLite (development, tests).
        await using var own = transaction == null ? await to.BeginTransactionAsync(cancel) : null;
        await using var command = to.CreateCommand();
        command.Transaction = transaction ?? own;
        command.CommandText = $"INSERT INTO {table} ({string.Join(", ", columns)}) VALUES ({string.Join(", ", columns.Select((_, i) => "@p" + i))})";
        for (var i = 0; i < columns.Length; i++)
        {
            var p = command.CreateParameter();
            p.ParameterName = "@p" + i;
            command.Parameters.Add(p);
        }
        while (await rows.ReadAsync(cancel))
        {
            for (var i = 0; i < columns.Length; i++)
                command.Parameters[i].Value = rows.GetValue(i);
            await command.ExecuteNonQueryAsync(cancel);
        }
        if (own != null)
            await own.CommitAsync(cancel);
    }
}
