# Changelog

## 3.0.3 - 2026-12-27

Sync safety: refuses to sync a schema into itself; a Full Refresh that fails keeps the old rows; Mirror no longer deletes rows when the key contains a date, timestamp or boolean. Sync screen: search in the schema dropdowns, tables and functions, ticked counts, and lists that reload when the profile changes. Also fixed: error 42P13 for changed functions without parameters.

## 3.0.2 - 2026-12-27

Sync: functions/procedures whose return columns, parameter names or defaults changed are now dropped and recreated (owner, permissions and comment kept) instead of stopping with error 42P13. Ones used by a view, trigger etc. are left unchanged and reported. Dry run flags both.

## 3.0.1 - 2026-10-26

(no notes)

## 3.0.0 — 2026-10-01

3.0.0 baseline: SSL/SSH tunnels, Data Compare, Schema Compare, grid editing, database picker in Transfer.

