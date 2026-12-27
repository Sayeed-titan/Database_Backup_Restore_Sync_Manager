# TODO — roadmap implementation (see ROADMAP.md)

- [x] 1. Themes: Light / Dark / System + accent picker, live switch, persisted
- [x] 2. Engine abstraction: `IDbProvider` + canonical types (PG, MSSQL, Oracle, MySQL, SQLite)
- [x] 3. Profiles: Oracle / MySQL / SQLite engines, in-dialog Test, extra options
- [x] 4. Transfer page: any engine → any engine, modes, dry run, compare, presets
- [x] 5. SQL Editor: AvalonEdit, run selection/statement, explain, transactions, explorer, history
- [x] 6. Export (CSV/TSV/JSON/INSERT) + CSV import
- [x] 7. Code converter: Oracle/T-SQL/MySQL → PG, PG → others; converter page
- [x] 8. Presets + History page (existing pages record into History too)
- [x] 9. Dependency manager in Settings (PG tools + Oracle Instant Client download)
- [x] 10. CLI `--run-preset` + Windows Task Scheduler page
- [x] 11. Sidebar navigation, remembers last page
- [x] 12. Engine Backup page: SQLite / MySQL / Oracle Data Pump
- [x] 13. Tests: 27 unit + 46 live end-to-end checks (PG 18, MSSQL 2022, SQLite)
- [x] 14. Build, publish, README / ROADMAP updated, version 3.0.0

## Open

### Sync gaps (each one reproduced on a throwaway PG18, 2026-12-27)

Data loss - fix first:
- [ ] Same source and target schema is allowed. Full Refresh then empties the tables and reports "Sync complete" (it truncates before it reads).
- [ ] Mirror deletes every row when the primary key contains a date, timestamp or boolean, and reports "Sync complete" (keys are compared as .NET text vs PostgreSQL text).
- [ ] Full Refresh truncates before the reload is known to work: if the reload fails, the target table stays empty.

Sync stops with an error:
- [ ] Data for a child table is written before its parent (alphabetical order) -> foreign key error. Full Refresh cannot truncate a table that others reference.
- [ ] Tables with array or enum columns, generated columns or GENERATED ALWAYS identity cannot be upserted/mirrored.
- [ ] A new table or column that uses an enum/custom type: the type is not created (table) or not found because it has no schema name (column).
- [ ] SQL functions that call a function later in the alphabet that is still missing in the target.
- [ ] Changing the type of a column that a view uses.

Silently incomplete:
- [ ] Existing tables: missing primary keys, unique/check/foreign keys, indexes, defaults and NOT NULL are neither synced nor reported ("structure already matches").
- [ ] New columns are added without their default and NOT NULL.
- [ ] Views, triggers and types are not synced or mentioned.
- [ ] Sequences are not moved after a data sync, so the next insert can fail with a duplicate key.
- [ ] Permissions of new tables/functions are not copied (new functions are callable by everyone).
- [ ] Syncing to a different schema name also changes that word inside function text.
- [ ] Not one transaction: when Sync stops, everything before that point stays applied.

### Other
- [ ] Live test against a real Oracle and MySQL server (no credentials/server here)
- [x] Build installer 3.0.0 (`installer\dist\PgBackupManager-Setup-3.0.0.exe`; Inno Setup is at %LOCALAPPDATA%\Programs\Inno Setup 6)
- [x] Cross-engine foreign keys / secondary indexes
- [x] Converter: (+) joins, CONNECT BY, BULK COLLECT, FORALL, collections
- [x] Result-grid editing (by primary key)
- [x] Schema compare between any two connections
- [x] Data compare (row diff + apply) between any two tables
- [x] SSH tunnel / SSL options on connections (SSL verified live on MSSQL + PG; SSH untested — no sshd here)
