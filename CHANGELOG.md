# Changelog

## 3.0.2 - 2026-12-27

Sync: functions/procedures whose return columns, parameter names or defaults changed are now dropped and recreated (owner, permissions and comment kept) instead of stopping with error 42P13. Ones used by a view, trigger etc. are left unchanged and reported. Dry run flags both.

## 3.0.1 - 2026-10-26

(no notes)

## 3.0.0 — 2026-10-01

3.0.0 baseline: SSL/SSH tunnels, Data Compare, Schema Compare, grid editing, database picker in Transfer.

