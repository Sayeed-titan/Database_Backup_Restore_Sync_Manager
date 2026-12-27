# PgBackupManager 3.0.3

- Built: 2026-12-27 14:13
- Git: 386ad18 (+ uncommitted changes)
- Installer: PgBackupManager-Setup-3.0.3.exe (74.2 MB)
- SHA256: CC1DF4A1D4C6D9F11AAB88100D55BDFF18DE4C718234E9EBED1DC4F0661963F0

## Notes

Sync safety: refuses to sync a schema into itself; a Full Refresh that fails keeps the old rows; Mirror no longer deletes rows when the key contains a date, timestamp or boolean. Sync screen: search in the schema dropdowns, tables and functions, ticked counts, and lists that reload when the profile changes. Also fixed: error 42P13 for changed functions without parameters.
