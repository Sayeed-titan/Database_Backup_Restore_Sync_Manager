# PgBackupManager 3.0.2

- Built: 2026-12-27 13:32
- Git: a8d1874 (+ uncommitted changes)
- Installer: PgBackupManager-Setup-3.0.2.exe (74.2 MB)
- SHA256: BBE81C90280E2C0D2346C7010DA2463E4918EDBFFB753C496D2247D5C4A2AC1B

## Notes

Sync: functions/procedures whose return columns, parameter names or defaults changed are now dropped and recreated (owner, permissions and comment kept) instead of stopping with error 42P13. Ones used by a view, trigger etc. are left unchanged and reported. Dry run flags both.
