using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Npgsql;
using NpgsqlTypes;
using PgBackupManager.Core.Models;

namespace PgBackupManager.Core.Services;

public enum DataSyncMode { FullRefresh, Upsert, Mirror }

public sealed class SyncOptions
{
    public required ConnectionProfile SourceProfile { get; init; }
    public required string SourcePassword { get; init; }
    public required ConnectionProfile TargetProfile { get; init; }
    public required string TargetPassword { get; init; }
    public required string SourceSchema { get; init; }
    public required string TargetSchema { get; init; }

    public bool SyncSchema { get; init; } = true;
    public bool SyncData { get; init; } = true;
    public DataSyncMode DataMode { get; init; } = DataSyncMode.Upsert;

    // Table names (no schema prefix).
    public IReadOnlyList<string> Tables { get; init; } = Array.Empty<string>();
    // "name(identity_args)" — matches DbObject.DisplayName for functions/procedures.
    public IReadOnlyList<string> RoutineSignatures { get; init; } = Array.Empty<string>();

    public bool DryRun { get; init; } = true;

    // Only required when a missing table needs full DDL, or Data Mode is
    // FullRefresh — both go through pg_dump/psql. Column-diff ALTERs, routine
    // sync, and Upsert/Mirror data sync work over plain Npgsql and don't need
    // either tool.
    public string? PgDumpExe { get; init; }
    public string? PsqlExe { get; init; }
}

public sealed record SyncResult(bool Ok, string Summary);

// Syncs a schema (or a chosen subset of its tables/functions/procedures) from
// a source connection into a target connection — same server or a completely
// different one, same schema name or a different one. Unlike Copy Schema
// (which always creates a brand-new, empty target), Sync assumes the target
// may already have its own structure and data, so every step is diff-based:
// only what's missing or different is touched, and existing target-only rows
// are left alone unless Mirror mode is explicitly chosen.
public sealed class SchemaSyncRunner
{
    public event EventHandler<string>? LogLine;

    public async Task<SyncResult> RunAsync(SyncOptions o, CancellationToken ct = default)
    {
        try
        {
            Log($">> sync '{o.SourceProfile.Database}'.{o.SourceSchema} @ {o.SourceProfile.Host} -> " +
                $"'{o.TargetProfile.Database}'.{o.TargetSchema} @ {o.TargetProfile.Host}" +
                (o.DryRun ? "   [DRY RUN — previewing only, nothing will be changed]" : ""));

            await using var src = new NpgsqlConnection(o.SourceProfile.BuildConnectionString(o.SourcePassword));
            await using var tgt = new NpgsqlConnection(o.TargetProfile.BuildConnectionString(o.TargetPassword));
            await src.OpenAsync(ct);
            await tgt.OpenAsync(ct);

            // Syncing a schema into itself is never useful, and Full Refresh would empty it.
            if (o.SourceSchema == o.TargetSchema && await IsSameDatabaseAsync(src, tgt, ct))
            {
                const string same = "Source and target are the same schema in the same database. Nothing was changed - pick a different source or target.";
                Log(">> ERROR: " + same);
                return new SyncResult(false, same);
            }

            var recreated = new List<string>();
            var leftUnchanged = new List<string>();

            if (o.SyncSchema)
            {
                await EnsureTargetSchemaAsync(tgt, o, ct);

                // Missing tables are created together in ONE pg_dump/psql pass
                // rather than one dump per table: pg_dump orders a multi-table
                // dump as every CREATE TABLE first, then every ALTER TABLE ADD
                // CONSTRAINT (foreign keys) at the end — the same safe order a
                // full schema dump uses. Dumping table-by-table loses that:
                // a table whose FK points at another table still missing in
                // the target (e.g. dbi_application -> dbi_batch, alphabetically
                // dumped first) fails with "relation ... does not exist" the
                // moment its own FK constraint tries to apply.
                var missingTables = new List<string>();
                foreach (var table in o.Tables)
                {
                    if (!await TableExistsAsync(tgt, o.TargetSchema, table, ct))
                        missingTables.Add(table);
                }
                if (missingTables.Count > 0)
                {
                    // A column default like "... bigint DEFAULT nextval('foo_seq')"
                    // needs foo_seq's own CREATE SEQUENCE to exist too — but if
                    // foo_seq isn't "owned by" any column of the tables actually
                    // selected here (SERIAL/IDENTITY columns aside, a plain
                    // nextval() default can point at any sequence), --table=
                    // for just these tables won't pull it in on its own, and the
                    // very first CREATE TABLE that references it fails outright.
                    // Found here and folded into the same dump so it lands
                    // before the table that needs it, same fix as the FK case.
                    var missingSeqs = new List<string>();
                    foreach (var (seqSchema, seqName) in await GetReferencedSequencesAsync(src, o.SourceSchema, missingTables, ct))
                    {
                        if (!string.Equals(seqSchema, o.SourceSchema, StringComparison.OrdinalIgnoreCase)) continue; // cross-schema sequence — out of scope for this sync
                        if (!await SequenceExistsAsync(tgt, o.TargetSchema, seqName, ct))
                            missingSeqs.Add(seqName);
                    }

                    Log($"  [table] {missingTables.Count} table(s) missing in target: {string.Join(", ", missingTables)} -> " +
                        (o.DryRun ? "would CREATE (full DDL via pg_dump, all together so FK/sequence order is correct)." : "creating together..."));
                    if (missingSeqs.Count > 0)
                        Log($"  [table] also pulling in {missingSeqs.Count} sequence(s) referenced by column defaults: {string.Join(", ", missingSeqs)}");
                    if (!o.DryRun) await CreateTablesViaDumpAsync(o, missingTables, missingSeqs, ct);
                }

                foreach (var table in o.Tables)
                {
                    ct.ThrowIfCancellationRequested();
                    await SyncTableSchemaAsync(src, tgt, o, table, ct);
                }
                if (o.RoutineSignatures.Count > 0)
                {
                    // Loaded once for the whole schema rather than per routine, so a
                    // remote target doesn't pay an extra round trip for each one.
                    var srcShapes = (await GetRoutineShapesAsync(src, o.SourceSchema, o.TargetSchema, ct)).ToDictionary(r => r.Signature);
                    var tgtShapes = (await GetRoutineShapesAsync(tgt, o.TargetSchema, o.TargetSchema, ct)).ToDictionary(r => r.Key);
                    foreach (var routine in o.RoutineSignatures)
                    {
                        ct.ThrowIfCancellationRequested();
                        RoutineShape? tgtShape = null;
                        var (name, routineArgs) = SplitSignature(routine); // no parameters = listed as plain "name", without "()"
                        if (srcShapes.TryGetValue($"{name}({routineArgs})", out var srcShape)) tgtShapes.TryGetValue(srcShape.Key, out tgtShape);
                        var outcome = await SyncRoutineAsync(src, tgt, o, routine, srcShape, tgtShape, ct);
                        if (outcome == RoutineOutcome.Recreated) recreated.Add(name);
                        if (outcome == RoutineOutcome.LeftUnchanged) leftUnchanged.Add(name);
                    }
                }
            }

            if (o.SyncData)
            {
                foreach (var table in o.Tables)
                {
                    ct.ThrowIfCancellationRequested();
                    await SyncTableDataAsync(src, tgt, o, table, ct);
                }
            }

            // Repeated at the end: one flagged routine is easy to miss among hundreds of log lines.
            if (recreated.Count > 0)
                Log($">> {recreated.Count} function(s)/procedure(s) {(o.DryRun ? "would be " : "")}dropped and recreated: {string.Join(", ", recreated)}");
            if (leftUnchanged.Count > 0)
                Log($">> {leftUnchanged.Count} function(s)/procedure(s) {(o.DryRun ? "would be " : "")}left unchanged because other objects use them: {string.Join(", ", leftUnchanged)}");

            var summary = o.DryRun ? "Dry run complete — no changes were made." : "Sync complete.";
            if (o.DryRun && recreated.Count > 0)
                summary += $" {recreated.Count} function(s)/procedure(s) would be dropped and recreated.";
            if (leftUnchanged.Count > 0)
                summary = (o.DryRun ? summary : "Sync finished.") +
                          $" {leftUnchanged.Count} function(s)/procedure(s) {(o.DryRun ? "would be " : "")}left unchanged — see the log.";
            Log(">> " + summary);
            return new SyncResult(true, summary);
        }
        catch (OperationCanceledException)
        {
            Log(">> Cancelled.");
            throw;
        }
        catch (Exception ex)
        {
            Log($">> ERROR: {ex.Message}");
            return new SyncResult(false, ex.Message);
        }
    }

    // Asks the server rather than comparing the profiles: one database can be reached
    // as localhost, 127.0.0.1, a DNS alias or through a tunnel. Advisory locks belong to
    // a single database, so the second connection is refused only if it is in the same one.
    private static async Task<bool> IsSameDatabaseAsync(NpgsqlConnection src, NpgsqlConnection tgt, CancellationToken ct)
    {
        var key = Random.Shared.NextInt64();
        async Task<bool> RunAsync(NpgsqlConnection conn, string function)
        {
            await using var cmd = new NpgsqlCommand($"SELECT {function}(@k)", conn);
            cmd.Parameters.AddWithValue("k", key);
            return await cmd.ExecuteScalarAsync(ct) is true;
        }

        await RunAsync(src, "pg_try_advisory_lock");
        var free = await RunAsync(tgt, "pg_try_advisory_lock");
        if (free) await RunAsync(tgt, "pg_advisory_unlock");
        await RunAsync(src, "pg_advisory_unlock");
        return !free;
    }

    // ---------------------------------------------------------------- schema

    // A CREATE TABLE / CREATE OR REPLACE FUNCTION replay fails immediately if
    // the target schema itself doesn't exist yet — unlike Copy Schema (which
    // always starts from an empty target), Sync's target schema can be a
    // brand-new name the user just typed, so this can't be assumed away.
    private async Task EnsureTargetSchemaAsync(NpgsqlConnection tgt, SyncOptions o, CancellationToken ct)
    {
        const string existsSql = "SELECT 1 FROM information_schema.schemata WHERE schema_name=@s";
        await using (var check = new NpgsqlCommand(existsSql, tgt))
        {
            check.Parameters.AddWithValue("s", o.TargetSchema);
            if (await check.ExecuteScalarAsync(ct) != null) return;
        }

        Log($"  [schema] target schema '{o.TargetSchema}' does not exist -> " + (o.DryRun ? "would CREATE SCHEMA." : "creating..."));
        if (o.DryRun) return;

        var safeName = o.TargetSchema.Replace("\"", "\"\"");
        await using var create = new NpgsqlCommand($"CREATE SCHEMA IF NOT EXISTS \"{safeName}\"", tgt);
        await create.ExecuteNonQueryAsync(ct);
    }

    private async Task SyncTableSchemaAsync(NpgsqlConnection src, NpgsqlConnection tgt, SyncOptions o, string table, CancellationToken ct)
    {
        if (!await TableExistsAsync(tgt, o.TargetSchema, table, ct))
        {
            Log($"  [table] '{table}' missing in target -> " + (o.DryRun ? "would CREATE (full DDL via pg_dump)." : "creating..."));
            if (!o.DryRun) await CreateTableViaDumpAsync(o, table, ct);
            return;
        }

        var srcCols = await GetColumnsAsync(src, o.SourceSchema, table, ct);
        var tgtCols = await GetColumnsAsync(tgt, o.TargetSchema, table, ct);
        var tgtNames = new HashSet<string>(tgtCols.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);
        var srcNames = new HashSet<string>(srcCols.Select(c => c.Name), StringComparer.OrdinalIgnoreCase);

        var statements = new List<string>();
        foreach (var c in srcCols.Where(c => !tgtNames.Contains(c.Name)))
            statements.Add($"ALTER TABLE \"{o.TargetSchema}\".\"{table}\" ADD COLUMN \"{c.Name}\" {c.SqlType};");

        foreach (var c in srcCols)
        {
            var match = tgtCols.FirstOrDefault(t => string.Equals(t.Name, c.Name, StringComparison.OrdinalIgnoreCase));
            if (match != null && !string.Equals(match.SqlType, c.SqlType, StringComparison.OrdinalIgnoreCase))
                statements.Add($"ALTER TABLE \"{o.TargetSchema}\".\"{table}\" ALTER COLUMN \"{c.Name}\" TYPE {c.SqlType} USING \"{c.Name}\"::{c.SqlType};");
        }

        var extra = tgtCols.Where(c => !srcNames.Contains(c.Name)).Select(c => c.Name).ToList();
        if (extra.Count > 0)
            Log($"  [table] '{table}': target has column(s) not in source — left alone (Sync never drops columns): {string.Join(", ", extra)}");

        if (statements.Count == 0)
        {
            Log($"  [table] '{table}': structure already matches.");
            return;
        }

        foreach (var sql in statements)
        {
            Log((o.DryRun ? "  [DRY RUN] " : "  [applying] ") + sql);
            if (!o.DryRun)
            {
                await using var cmd = new NpgsqlCommand(sql, tgt);
                await cmd.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private enum RoutineOutcome { Replaced, Recreated, LeftUnchanged, NotFound }

    private async Task<RoutineOutcome> SyncRoutineAsync(
        NpgsqlConnection src, NpgsqlConnection tgt, SyncOptions o, string signature,
        RoutineShape? srcShape, RoutineShape? tgtShape, CancellationToken ct)
    {
        var (name, args) = SplitSignature(signature);
        const string sql = @"
SELECT pg_get_functiondef(p.oid)
FROM pg_proc p
JOIN pg_namespace n ON p.pronamespace = n.oid
WHERE n.nspname=@s AND p.proname=@n AND pg_get_function_identity_arguments(p.oid)=@a";
        await using var cmd = new NpgsqlCommand(sql, src);
        cmd.Parameters.AddWithValue("s", o.SourceSchema);
        cmd.Parameters.AddWithValue("n", name);
        cmd.Parameters.AddWithValue("a", args);
        var def = (string?)await cmd.ExecuteScalarAsync(ct);
        if (def is null)
        {
            Log($"  [routine] '{signature}' not found in source — skipped.");
            return RoutineOutcome.NotFound;
        }

        if (!string.Equals(o.SourceSchema, o.TargetSchema, StringComparison.OrdinalIgnoreCase))
            def = RenameSchemaInText(def, o.SourceSchema, o.TargetSchema);

        if (srcShape != null && tgtShape != null && RecreateReason(srcShape, tgtShape) is { } reason)
        {
            var users = await GetRoutineDependentsAsync(tgt, tgtShape.Oid, ct);
            if (users.Count > 0)
            {
                Log($">> [routine] {signature}: {reason}. That needs a DROP, but it is used by {string.Join(", ", users)} -> " +
                    (o.DryRun ? "would be left unchanged." : "left unchanged."));
                return RoutineOutcome.LeftUnchanged;
            }

            Log((o.DryRun ? ">> [DRY RUN] would DROP and recreate routine " : ">> [applying] DROP and recreate routine ") + $"{signature}: {reason}");
            if (!o.DryRun) await RecreateRoutineAsync(tgt, tgtShape.Oid, def, ct);
            return RoutineOutcome.Recreated;
        }

        Log((o.DryRun ? "  [DRY RUN] would CREATE OR REPLACE routine " : "  [applying] CREATE OR REPLACE routine ") + signature);
        if (!o.DryRun)
        {
            await using var apply = new NpgsqlCommand(def, tgt);
            await apply.ExecuteNonQueryAsync(ct);
        }
        return RoutineOutcome.Replaced;
    }

    // Why CREATE OR REPLACE would refuse to update tgt with src's definition
    // (SQLSTATE 42P13), or null when a plain replace is allowed. Mirrors the
    // checks PostgreSQL makes, and is catalog-only so a dry run can use it too.
    internal static string? RecreateReason(RoutineShape src, RoutineShape tgt)
    {
        if (src.Returns != tgt.Returns)
            return $"return type changes from {tgt.Returns} to {src.Returns}";

        // A single OUT/TABLE column comes back as that type itself, not a record;
        // PostgreSQL allows renaming it, so only record-shaped results are compared.
        if (src.Returns is "record" or "SETOF record" or "procedure" && !src.OutColumns.SequenceEqual(tgt.OutColumns))
        {
            var added = src.OutColumns.Except(tgt.OutColumns).ToList();
            var removed = tgt.OutColumns.Except(src.OutColumns).ToList();
            var parts = new List<string>();
            if (added.Count > 0) parts.Add("new: " + string.Join(", ", added));
            if (removed.Count > 0) parts.Add("gone: " + string.Join(", ", removed));
            return $"return columns change ({(parts.Count > 0 ? string.Join("; ", parts) : "different order")})";
        }

        // Naming a previously unnamed parameter is allowed; renaming one is not.
        for (int i = 0; i < tgt.InputNames.Length; i++)
        {
            var now = i < src.InputNames.Length ? src.InputNames[i] : "";
            if (tgt.InputNames[i] != "" && tgt.InputNames[i] != now)
                return $"parameter {tgt.InputNames[i]} is now {(now == "" ? "unnamed" : now)}";
        }

        return src.DefaultCount < tgt.DefaultCount ? "a parameter default is removed" : null;
    }

    // CREATE OR REPLACE keeps the owner, permissions and comment; a DROP loses
    // them, so they are read first and put back. All in one transaction: if any
    // step fails, the original routine is still there.
    private static async Task RecreateRoutineAsync(NpgsqlConnection tgt, uint oid, string createSql, CancellationToken ct)
    {
        await using var tx = await tgt.BeginTransactionAsync(ct);

        string sig, owner, acl;
        string? comment;
        await using (var read = new NpgsqlCommand(@"
SELECT oid::regprocedure::text, pg_get_userbyid(proowner)::text,
       coalesce(proacl, acldefault('f', proowner))::text, obj_description(oid, 'pg_proc')
FROM pg_proc WHERE oid=@oid", tgt))
        {
            read.Parameters.AddWithValue("oid", NpgsqlDbType.Oid, oid);
            await using var r = await read.ExecuteReaderAsync(ct);
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException("The routine was removed from the target while syncing.");
            sig = r.GetString(0);
            owner = r.GetString(1);
            acl = r.GetString(2);
            comment = r.IsDBNull(3) ? null : r.GetString(3);
        }

        await ExecAsync($"DROP ROUTINE {sig}"); // no CASCADE, on purpose
        await ExecAsync(createSql);

        await ExecGeneratedAsync(@"
SELECT format('ALTER ROUTINE %s OWNER TO %I', oid::regprocedure, @owner)
FROM pg_proc WHERE oid = CAST(@sig AS regprocedure) AND pg_get_userbyid(proowner) <> @owner", ("owner", owner));

        await ExecGeneratedAsync(@"
WITH me AS (SELECT oid, proowner, proacl FROM pg_proc WHERE oid = CAST(@sig AS regprocedure)),
old AS (SELECT grantee, is_grantable FROM aclexplode(CAST(@acl AS aclitem[]))),
cur AS (SELECT a.grantee, a.is_grantable FROM me, aclexplode(coalesce(me.proacl, acldefault('f', me.proowner))) a),
todo AS (
    SELECT 1 AS step, x.* FROM (SELECT * FROM cur EXCEPT SELECT * FROM old) x
    UNION ALL
    SELECT 2, x.* FROM (SELECT * FROM old EXCEPT SELECT * FROM cur) x),
named AS (SELECT step, is_grantable, CASE WHEN grantee = 0 THEN 'PUBLIC' ELSE quote_ident(pg_get_userbyid(grantee)) END AS who FROM todo)
SELECT CASE WHEN step = 1 THEN format('REVOKE ALL ON ROUTINE %s FROM %s', me.oid::regprocedure, who)
            ELSE format('GRANT EXECUTE ON ROUTINE %s TO %s', me.oid::regprocedure, who) || CASE WHEN is_grantable THEN ' WITH GRANT OPTION' ELSE '' END END
FROM named, me ORDER BY step", ("acl", acl));

        if (comment != null)
            await ExecGeneratedAsync("SELECT format('COMMENT ON ROUTINE %s IS %L', CAST(@sig AS regprocedure), @comment)", ("comment", comment));

        await tx.CommitAsync(ct);

        async Task ExecAsync(string sql)
        {
            await using var cmd = new NpgsqlCommand(sql, tgt);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        // Runs a query that returns SQL statements (names quoted by the server), then runs those.
        async Task ExecGeneratedAsync(string sql, (string Name, string Value) arg)
        {
            var statements = new List<string>();
            await using (var cmd = new NpgsqlCommand(sql, tgt))
            {
                cmd.Parameters.AddWithValue("sig", NpgsqlDbType.Text, sig);
                cmd.Parameters.AddWithValue(arg.Name, NpgsqlDbType.Text, arg.Value);
                await using var r = await cmd.ExecuteReaderAsync(ct);
                while (await r.ReadAsync(ct)) statements.Add(r.GetString(0));
            }
            foreach (var s in statements) await ExecAsync(s);
        }
    }

    // A brand-new table has no ALTER-based equivalent worth hand-rolling —
    // pg_dump already knows how to emit the full CREATE TABLE plus its
    // indexes, defaults, sequences and constraints correctly. Reuses the same
    // word-boundary schema rename SchemaCopyRunner verified against real COPY
    // data, even though a schema-only dump never contains a COPY block.
    private async Task CreateTableViaDumpAsync(SyncOptions o, string table, CancellationToken ct)
        => await CreateTablesViaDumpAsync(o, new List<string> { table }, new List<string>(), ct);

    // Same as above but for several tables (plus any extra sequences their
    // column defaults need) in ONE pg_dump/psql pass — required whenever any
    // of them has a foreign key to another table in the same batch, or a
    // DEFAULT nextval() pointing at a sequence not owned by the batch itself,
    // since pg_dump only orders CREATE SEQUENCE / CREATE TABLE before the
    // ALTER TABLE ADD CONSTRAINT / DEFAULT statements that need them when it
    // dumps them all together. One dump per table loses that guarantee
    // entirely.
    private async Task CreateTablesViaDumpAsync(SyncOptions o, List<string> tables, List<string> extraSequences, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(o.PgDumpExe) || string.IsNullOrEmpty(o.PsqlExe))
            throw new InvalidOperationException("pg_dump.exe / psql.exe not configured — set them in Settings to create missing tables.");

        var dumpFile = Path.Combine(Path.GetTempPath(), $"sync_{Guid.NewGuid():N}.sql");
        var renamedFile = Path.Combine(Path.GetTempPath(), $"sync_{Guid.NewGuid():N}_renamed.sql");
        var srcEnv = PgToolEndpoint.Env(o.SourceProfile, o.SourcePassword);
        var tgtEnv = PgToolEndpoint.Env(o.TargetProfile, o.TargetPassword);
        var tableList = string.Join(", ", tables);
        try
        {
            var dumpArgs = new List<string>
            {
                $"--host={o.SourceProfile.EndpointHost}", $"--port={o.SourceProfile.EndpointPort}",
                $"--username={o.SourceProfile.Username}", $"--dbname={o.SourceProfile.Database}",
                $"--file={dumpFile}", "--format=plain", "--schema-only", "--no-owner", "--no-privileges", "--no-password",
            };
            foreach (var table in tables)
                dumpArgs.Add($"--table=\"{o.SourceSchema}\".\"{table}\"");
            foreach (var seq in extraSequences)
                dumpArgs.Add($"--table=\"{o.SourceSchema}\".\"{seq}\"");
            var dumpExit = await RunLogged(o.PgDumpExe!, dumpArgs, srcEnv, ct);
            if (dumpExit != 0) throw new InvalidOperationException($"pg_dump failed (exit {dumpExit}) creating '{tableList}'.");

            RenameOrCopy(dumpFile, renamedFile, o.SourceSchema, o.TargetSchema);

            var restoreArgs = new List<string>
            {
                $"--host={o.TargetProfile.EndpointHost}", $"--port={o.TargetProfile.EndpointPort}",
                $"--username={o.TargetProfile.Username}", $"--dbname={o.TargetProfile.Database}",
                "--no-password", "--no-psqlrc", "--single-transaction", "-v", "ON_ERROR_STOP=1", $"--file={renamedFile}",
            };
            var restoreExit = await RunLogged(o.PsqlExe!, restoreArgs, tgtEnv, ct);
            if (restoreExit != 0) throw new InvalidOperationException($"psql failed (exit {restoreExit}) creating '{tableList}'.");
        }
        finally
        {
            TryDelete(dumpFile);
            TryDelete(renamedFile);
        }
    }

    // ------------------------------------------------------------------ data

    private async Task SyncTableDataAsync(NpgsqlConnection src, NpgsqlConnection tgt, SyncOptions o, string table, CancellationToken ct)
    {
        if (!await TableExistsAsync(tgt, o.TargetSchema, table, ct))
        {
            Log($"  [data] '{table}': target table doesn't exist yet — skipping data sync (enable Schema Sync to create it first).");
            return;
        }

        switch (o.DataMode)
        {
            case DataSyncMode.FullRefresh:
                await FullRefreshAsync(o, table, ct);
                break;
            case DataSyncMode.Upsert:
                await UpsertAsync(src, tgt, o, table, mirror: false, ct);
                break;
            case DataSyncMode.Mirror:
                await UpsertAsync(src, tgt, o, table, mirror: true, ct);
                break;
        }
    }

    private async Task FullRefreshAsync(SyncOptions o, string table, CancellationToken ct)
    {
        Log($"  [data] '{table}': FULL REFRESH" + (o.DryRun
            ? " (dry run — would TRUNCATE target then reload every row from source)"
            : " — replacing every row in the target..."));
        if (o.DryRun) return;

        if (string.IsNullOrEmpty(o.PgDumpExe) || string.IsNullOrEmpty(o.PsqlExe))
            throw new InvalidOperationException("pg_dump.exe / psql.exe not configured — set them in Settings for Full Refresh.");

        var dumpFile = Path.Combine(Path.GetTempPath(), $"sync_{Guid.NewGuid():N}.sql");
        var renamedFile = Path.Combine(Path.GetTempPath(), $"sync_{Guid.NewGuid():N}_renamed.sql");
        var srcEnv = PgToolEndpoint.Env(o.SourceProfile, o.SourcePassword);
        var tgtEnv = PgToolEndpoint.Env(o.TargetProfile, o.TargetPassword);
        try
        {
            var dumpArgs = new List<string>
            {
                $"--host={o.SourceProfile.EndpointHost}", $"--port={o.SourceProfile.EndpointPort}",
                $"--username={o.SourceProfile.Username}", $"--dbname={o.SourceProfile.Database}",
                $"--file={dumpFile}", "--format=plain", "--data-only",
                $"--table=\"{o.SourceSchema}\".\"{table}\"", "--no-owner", "--no-privileges", "--no-password",
            };
            var dumpExit = await RunLogged(o.PgDumpExe!, dumpArgs, srcEnv, ct);
            if (dumpExit != 0) throw new InvalidOperationException($"pg_dump failed (exit {dumpExit}) reading '{table}'. The target table was not changed.");

            RenameOrCopy(dumpFile, renamedFile, o.SourceSchema, o.TargetSchema);

            // The TRUNCATE runs in the same transaction as the load, and only once the
            // source has been read: if anything fails, the old rows are still there.
            var restoreArgs = new List<string>
            {
                $"--host={o.TargetProfile.EndpointHost}", $"--port={o.TargetProfile.EndpointPort}",
                $"--username={o.TargetProfile.Username}", $"--dbname={o.TargetProfile.Database}",
                "--no-password", "--no-psqlrc", "--single-transaction", "-v", "ON_ERROR_STOP=1",
                $"--command=TRUNCATE TABLE \"{o.TargetSchema}\".\"{table}\"", $"--file={renamedFile}",
            };
            var restoreExit = await RunLogged(o.PsqlExe!, restoreArgs, tgtEnv, ct);
            if (restoreExit != 0) throw new InvalidOperationException($"psql failed (exit {restoreExit}) loading data for '{table}'. Its old rows were kept.");
        }
        finally
        {
            TryDelete(dumpFile);
            TryDelete(renamedFile);
        }
    }

    private async Task UpsertAsync(NpgsqlConnection src, NpgsqlConnection tgt, SyncOptions o, string table, bool mirror, CancellationToken ct)
    {
        var pk = await GetPrimaryKeyColumnsAsync(tgt, o.TargetSchema, table, ct);
        if (pk.Count == 0)
        {
            Log($"  [data] '{table}': target has no primary key — cannot {(mirror ? "mirror" : "upsert")}. Use Full Refresh instead. Skipped.");
            return;
        }

        var colInfos = await GetColumnsAsync(src, o.SourceSchema, table, ct);
        var cols = colInfos.Select(c => c.Name).ToList();
        var dbTypes = colInfos.Select(c => MapDbType(c.DataType)).ToList();
        var unknownCols = colInfos.Where((c, i) => dbTypes[i] == NpgsqlDbType.Unknown).Select(c => c.Name).ToList();
        if (unknownCols.Count > 0)
            Log($"  [data] '{table}': non-standard column type(s) sent as text, double-check results for: {string.Join(", ", unknownCols)}");

        var updateCols = cols.Where(c => !pk.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();

        Log($"  [data] '{table}': {(mirror ? "MIRROR" : "UPSERT")} by key ({string.Join(", ", pk)})" + (o.DryRun ? " (dry run)" : ""));

        var quotedCols = string.Join(", ", cols.Select(c => $"\"{c}\""));
        var selectSql = $"SELECT {quotedCols} FROM \"{o.SourceSchema}\".\"{table}\";";

        const int batchSize = 200;
        var batch = new List<object?[]>(batchSize);
        var keysSeen = mirror ? new List<object?[]>() : null;
        var pkIndexes = pk.Select(k => cols.FindIndex(c => string.Equals(c, k, StringComparison.OrdinalIgnoreCase))).ToArray();
        long total = 0;

        await using (var readCmd = new NpgsqlCommand(selectSql, src))
        await using (var reader = await readCmd.ExecuteReaderAsync(ct))
        {
            while (await reader.ReadAsync(ct))
            {
                ct.ThrowIfCancellationRequested();
                var row = new object?[cols.Count];
                for (int i = 0; i < cols.Count; i++) row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                batch.Add(row);
                keysSeen?.Add(pkIndexes.Select(i => row[i]).ToArray());
                total++;

                if (batch.Count >= batchSize)
                {
                    if (!o.DryRun) await FlushUpsertBatchAsync(tgt, o.TargetSchema, table, cols, dbTypes, pk, updateCols, batch, ct);
                    batch.Clear();
                }
            }
        }
        if (batch.Count > 0 && !o.DryRun)
            await FlushUpsertBatchAsync(tgt, o.TargetSchema, table, cols, dbTypes, pk, updateCols, batch, ct);

        Log($"    {(o.DryRun ? "would upsert" : "upserted")} {total} row(s).");

        if (mirror)
        {
            if (o.DryRun)
            {
                Log("    (dry run) would delete target rows not present in source (by key).");
            }
            else
            {
                var deleted = await DeleteExtraRowsAsync(tgt, o.TargetSchema, table, pk, pkIndexes.Select(i => dbTypes[i]).ToList(), keysSeen!, ct);
                Log($"    deleted {deleted} row(s) from target not present in source.");
            }
        }
    }

    private static async Task FlushUpsertBatchAsync(
        NpgsqlConnection tgt, string schema, string table,
        List<string> cols, List<NpgsqlDbType> dbTypes, List<string> pk, List<string> updateCols,
        List<object?[]> rows, CancellationToken ct)
    {
        var colList = string.Join(", ", cols.Select(c => $"\"{c}\""));
        var pkList = string.Join(", ", pk.Select(c => $"\"{c}\""));
        var updateSet = updateCols.Count > 0
            ? string.Join(", ", updateCols.Select(c => $"\"{c}\"=EXCLUDED.\"{c}\""))
            : null;

        var values = new StringBuilder();
        var cmd = new NpgsqlCommand { Connection = tgt };
        int p = 0;
        for (int r = 0; r < rows.Count; r++)
        {
            if (r > 0) values.Append(',');
            values.Append('(');
            for (int c = 0; c < cols.Count; c++)
            {
                if (c > 0) values.Append(',');
                var pname = $"p{p++}";
                values.Append('@').Append(pname);
                var type = dbTypes[c] == NpgsqlDbType.Unknown ? NpgsqlDbType.Text : dbTypes[c];
                cmd.Parameters.Add(new NpgsqlParameter(pname, type) { Value = rows[r][c] ?? DBNull.Value });
            }
            values.Append(')');
        }

        cmd.CommandText = $"INSERT INTO \"{schema}\".\"{table}\" ({colList}) VALUES {values} " +
                           $"ON CONFLICT ({pkList}) DO " +
                           (updateSet is null ? "NOTHING;" : $"UPDATE SET {updateSet};");
        await using (cmd)
            await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<int> DeleteExtraRowsAsync(
        NpgsqlConnection tgt, string schema, string table, List<string> pk, List<NpgsqlDbType> pkTypes, List<object?[]> keepKeys, CancellationToken ct)
    {
        // Same column types as the table itself. Comparing keys as text doesn't work: .NET and
        // PostgreSQL write dates and booleans differently, so no key matched and every row was deleted.
        var tempCols = pk.Select((_, i) => $"k{i}").ToList();
        var createSql = $"CREATE TEMP TABLE sync_keep_keys AS SELECT {string.Join(", ", pk.Select((c, i) => $"\"{c}\" AS k{i}"))} FROM \"{schema}\".\"{table}\" WITH NO DATA;";
        await using (var create = new NpgsqlCommand(createSql, tgt))
            await create.ExecuteNonQueryAsync(ct);

        try
        {
            const int batchSize = 500;
            for (int i = 0; i < keepKeys.Count; i += batchSize)
            {
                var slice = keepKeys.Skip(i).Take(batchSize).ToList();
                var cmd = new NpgsqlCommand { Connection = tgt };
                var values = new StringBuilder();
                int p = 0;
                for (int r = 0; r < slice.Count; r++)
                {
                    if (r > 0) values.Append(',');
                    values.Append('(');
                    for (int c = 0; c < pk.Count; c++)
                    {
                        if (c > 0) values.Append(',');
                        var pname = $"k{p++}";
                        values.Append('@').Append(pname);
                        var type = pkTypes[c] == NpgsqlDbType.Unknown ? NpgsqlDbType.Text : pkTypes[c];
                        cmd.Parameters.Add(new NpgsqlParameter(pname, type) { Value = slice[r][c] ?? DBNull.Value });
                    }
                    values.Append(')');
                }
                cmd.CommandText = $"INSERT INTO sync_keep_keys ({string.Join(",", tempCols)}) VALUES {values};";
                await using (cmd) await cmd.ExecuteNonQueryAsync(ct);
            }

            var joinCond = string.Join(" AND ", pk.Select((c, i) => $"t.\"{c}\" = k.k{i}"));
            var deleteSql = $"DELETE FROM \"{schema}\".\"{table}\" t WHERE NOT EXISTS (SELECT 1 FROM sync_keep_keys k WHERE {joinCond});";
            await using var del = new NpgsqlCommand(deleteSql, tgt);
            return await del.ExecuteNonQueryAsync(ct);
        }
        finally
        {
            await using var drop = new NpgsqlCommand("DROP TABLE IF EXISTS sync_keep_keys;", tgt);
            try { await drop.ExecuteNonQueryAsync(ct); } catch { }
        }
    }

    // --------------------------------------------------------------- catalog

    private sealed record ColumnInfo(string Name, string SqlType, string DataType);

    // Key = name + input types, which is what PostgreSQL itself uses to decide
    // whether CREATE OR REPLACE hits an existing routine. Signature can't be used
    // for that: it also contains the parameter names.
    internal sealed record RoutineShape(
        string Signature, string Key, uint Oid, string Returns, string[] OutColumns, string[] InputNames, int DefaultCount);

    // typeSchema: types living in `schema` are reported under this name, so the
    // two sides still compare equal when Sync is renaming the schema.
    private static async Task<List<RoutineShape>> GetRoutineShapesAsync(NpgsqlConnection conn, string schema, string typeSchema, CancellationToken ct)
    {
        static string TypeName(string oid) => $@"(SELECT CASE tn.nspname WHEN 'pg_catalog' THEN format_type(ty.oid, NULL) WHEN @s THEN @t || '.' || ty.typname ELSE tn.nspname || '.' || ty.typname END
    FROM pg_type ty JOIN pg_namespace tn ON tn.oid = ty.typnamespace WHERE ty.oid = {oid})";

        var sql = $@"
SELECT p.proname || '(' || pg_get_function_identity_arguments(p.oid) || ')',
       p.proname || '(' || array_to_string(ARRAY(
           SELECT {TypeName("a.t")} FROM unnest(p.proargtypes::oid[]) WITH ORDINALITY a(t, i) ORDER BY a.i), ', ') || ')',
       p.oid,
       CASE WHEN p.prokind = 'p' THEN 'procedure' ELSE CASE WHEN p.proretset THEN 'SETOF ' ELSE '' END || {TypeName("p.prorettype")} END,
       ARRAY(SELECT coalesce(a.name, '') || ' ' || {TypeName("a.t")}
             FROM unnest(p.proallargtypes, p.proargmodes, p.proargnames) WITH ORDINALITY a(t, mode, name, i)
             WHERE a.mode IN ('o', 'b', 't') ORDER BY a.i),
       ARRAY(SELECT coalesce(a.name, '')
             FROM unnest(p.proargnames, p.proargmodes) WITH ORDINALITY a(name, mode, i)
             WHERE a.mode IS NULL OR a.mode IN ('i', 'b', 'v') ORDER BY a.i),
       p.pronargdefaults::int
FROM pg_proc p
JOIN pg_namespace n ON n.oid = p.pronamespace
WHERE n.nspname = @s AND p.prokind IN ('f', 'p')";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("s", schema);
        cmd.Parameters.AddWithValue("t", typeSchema);
        var list = new List<RoutineShape>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
            list.Add(new RoutineShape(r.GetString(0), r.GetString(1), r.GetFieldValue<uint>(2), r.GetString(3),
                r.GetFieldValue<string[]>(4), r.GetFieldValue<string[]>(5), r.GetInt32(6)));
        return list;
    }

    // Views, triggers, defaults, indexes... built on the routine. Any of these
    // either blocks a DROP or would silently be dropped along with it.
    private static async Task<List<string>> GetRoutineDependentsAsync(NpgsqlConnection conn, uint oid, CancellationToken ct)
    {
        const string sql = @"
SELECT DISTINCT pg_describe_object(classid, objid, objsubid)
FROM pg_depend WHERE refclassid = 'pg_proc'::regclass AND refobjid = @oid ORDER BY 1";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("oid", NpgsqlDbType.Oid, oid);
        var list = new List<string>();
        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
        return list;
    }

    private static async Task<bool> TableExistsAsync(NpgsqlConnection conn, string schema, string table, CancellationToken ct)
    {
        const string sql = "SELECT 1 FROM information_schema.tables WHERE table_schema=@s AND table_name=@t";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("s", schema);
        cmd.Parameters.AddWithValue("t", table);
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    private static async Task<bool> SequenceExistsAsync(NpgsqlConnection conn, string schema, string sequence, CancellationToken ct)
    {
        const string sql = "SELECT 1 FROM information_schema.sequences WHERE sequence_schema=@s AND sequence_name=@n";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("s", schema);
        cmd.Parameters.AddWithValue("n", sequence);
        return await cmd.ExecuteScalarAsync(ct) != null;
    }

    // A column default of "DEFAULT nextval('some_seq'::regclass)" doesn't
    // necessarily belong to any of the tables it's found on — pg_get_serial_sequence
    // resolves the real owning sequence regardless, so this catches it even
    // when it's not a same-name SERIAL/IDENTITY column.
    private static async Task<List<(string Schema, string Name)>> GetReferencedSequencesAsync(
        NpgsqlConnection conn, string schema, List<string> tables, CancellationToken ct)
    {
        const string sql = @"
SELECT DISTINCT pg_get_serial_sequence(format('%I.%I', table_schema, table_name), column_name) AS seq
FROM information_schema.columns
WHERE table_schema=@s AND table_name = ANY(@t) AND column_default LIKE 'nextval(%';";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("s", schema);
        cmd.Parameters.AddWithValue("t", tables.ToArray());
        var result = new List<(string, string)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (reader.IsDBNull(0)) continue;
            var full = reader.GetString(0);
            var dot = full.LastIndexOf('.');
            result.Add(dot < 0 ? (schema, full) : (full[..dot], full[(dot + 1)..]));
        }
        return result;
    }

    private static async Task<List<ColumnInfo>> GetColumnsAsync(NpgsqlConnection conn, string schema, string table, CancellationToken ct)
    {
        const string sql = @"
SELECT column_name, data_type, udt_name, character_maximum_length, numeric_precision, numeric_scale
FROM information_schema.columns
WHERE table_schema=@s AND table_name=@t
ORDER BY ordinal_position;";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("s", schema);
        cmd.Parameters.AddWithValue("t", table);
        var list = new List<ColumnInfo>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var dataType = reader.GetString(1);
            var udt = reader.GetString(2);
            int? maxLen = reader.IsDBNull(3) ? null : reader.GetInt32(3);
            int? precision = reader.IsDBNull(4) ? null : reader.GetInt32(4);
            int? scale = reader.IsDBNull(5) ? null : reader.GetInt32(5);
            list.Add(new ColumnInfo(reader.GetString(0), BuildSqlType(dataType, udt, maxLen, precision, scale), dataType));
        }
        return list;
    }

    private static async Task<List<string>> GetPrimaryKeyColumnsAsync(NpgsqlConnection conn, string schema, string table, CancellationToken ct)
    {
        const string sql = @"
SELECT a.attname
FROM pg_index i
JOIN pg_attribute a ON a.attrelid = i.indrelid AND a.attnum = ANY(i.indkey)
JOIN pg_class c ON c.oid = i.indrelid
JOIN pg_namespace n ON n.oid = c.relnamespace
WHERE i.indisprimary AND n.nspname=@s AND c.relname=@t
ORDER BY array_position(i.indkey, a.attnum);";
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("s", schema);
        cmd.Parameters.AddWithValue("t", table);
        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct)) list.Add(reader.GetString(0));
        return list;
    }

    private static string BuildSqlType(string dataType, string udtName, int? maxLen, int? precision, int? scale) => dataType switch
    {
        "character varying" => maxLen.HasValue ? $"varchar({maxLen})" : "varchar",
        "character" => maxLen.HasValue ? $"char({maxLen})" : "char",
        "numeric" => precision.HasValue && scale.HasValue ? $"numeric({precision},{scale})" : "numeric",
        "USER-DEFINED" => udtName,
        "ARRAY" => udtName.StartsWith("_") ? udtName[1..] + "[]" : udtName + "[]",
        _ => dataType
    };

    private static NpgsqlDbType MapDbType(string dataType) => dataType switch
    {
        "integer" => NpgsqlDbType.Integer,
        "bigint" => NpgsqlDbType.Bigint,
        "smallint" => NpgsqlDbType.Smallint,
        "numeric" => NpgsqlDbType.Numeric,
        "real" => NpgsqlDbType.Real,
        "double precision" => NpgsqlDbType.Double,
        "boolean" => NpgsqlDbType.Boolean,
        "text" => NpgsqlDbType.Text,
        "character varying" => NpgsqlDbType.Varchar,
        "character" => NpgsqlDbType.Char,
        "date" => NpgsqlDbType.Date,
        "timestamp without time zone" => NpgsqlDbType.Timestamp,
        "timestamp with time zone" => NpgsqlDbType.TimestampTz,
        "time without time zone" => NpgsqlDbType.Time,
        "uuid" => NpgsqlDbType.Uuid,
        "jsonb" => NpgsqlDbType.Jsonb,
        "json" => NpgsqlDbType.Json,
        "bytea" => NpgsqlDbType.Bytea,
        _ => NpgsqlDbType.Unknown,
    };

    private static (string Name, string Args) SplitSignature(string signature)
    {
        var i = signature.IndexOf('(');
        if (i < 0) return (signature, "");
        return (signature[..i], signature[(i + 1)..^1]);
    }

    private static string RenameSchemaInText(string sql, string from, string to)
        => new Regex($@"\b{Regex.Escape(from)}\b").Replace(sql, to);

    private static void RenameOrCopy(string inputPath, string outputPath, string sourceSchema, string targetSchema)
    {
        if (string.Equals(sourceSchema, targetSchema, StringComparison.OrdinalIgnoreCase))
            File.Copy(inputPath, outputPath, true);
        else
            SchemaCopyRunner.RenameSchema(inputPath, outputPath, sourceSchema, targetSchema);
    }

    private async Task<int> RunLogged(string exe, List<string> args, IReadOnlyDictionary<string, string> env, CancellationToken ct)
    {
        var runner = new ProcessRunner();
        runner.StdoutLine += (_, l) => Log("    " + l);
        runner.StderrLine += (_, l) => Log("    " + l);
        return await runner.RunAsync(exe, args, env, ct: ct);
    }

    private void Log(string line) => LogLine?.Invoke(this, line);

    private static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }
}
