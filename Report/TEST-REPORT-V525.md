# V525 Windows acceptance — 2026-12-28

- V524 CLI build: reproduced CS1061 (1 error). V525 Release build/publish: exit 0, 0 errors, 1 existing UI warning (CS0114).
- Actual old ProgramData checkout files: Basic User rejected read/write, accepted exclusive read on both, no ACL changes. Windows UAC was disabled; `runas /trustlevel:0x20000` provided an actual non-administrator child. No UAC change.
- Actual Publish Only originally failed at QueryDosDevice with Win32 error 5 under Basic User. Mount manager volume GUID and actual mounted drive paths were accessible. Native Publish Only passed after the repair.
- `Test-V525CliCheckoutAcceptance.ps1`: 20 assertions passed, exit 0, Administrator=False. SUBST fixture creation was denied by the standard token; real alias scenario explicitly skipped. Source overlap and drive-root rejection passed. Actual failing C# compile returned native exit 1.
- Admin compile rejected before build, CLI exit 1 with deploymentPerformed=false. V471 malformed-mutating-argument suite printed PASS; individual expected error exits 2.
- Production deployment and database are not modified by these tests.
