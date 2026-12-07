# V383 — Initial IIS PowerShell CLIXML progress false-failure correction

Baseline 84f275eff78ebd382f0150ef97f597cf135da9d4 / V382. Owner screenshot shows elapsed 02:56, Deployment failed / Recovery failed and the initial IIS configuration exception with CLIXML progress records ("Preparing modules for first use."). The screenshot does not establish process exit code, stdout site ID, whether CommitChanges completed, or actual IIS state. Do not infer prior site creation succeeded or that recovery markers can be removed.

## Confirmed source defect
RunInitialIisConfigurationAsync rejected every nonempty stderr before reading the site ID. Windows PowerShell -EncodedCommand may serialize progress records on stderr, including first-use module initialization, even on a successful command. This is a source defect that can explain the observed symptom.

## Correction
- Suppress progress with ProgressPreference=SilentlyContinue before Add-Type; ErrorActionPreference=Stop remains.
- Only the shared initial IIS configuration command uses the new evidence validator. A successful exit and one positive site ID (matching expected ID when present) are mandatory. Reject truncated stdout. Accept empty stderr or complete, strictly typed canonical PowerShell progress-only CLIXML; require exact XML namespace/record shape and valid type references, bound input, prohibit DTD and external entity resolution. Nonzero exit, warnings, mixed error/progress, unknown or incomplete XML, plain stderr, missing/duplicate/mismatched IDs remain blocking. No global command runner changes. Original raw log evidence retained, concise failure text refers to the log.
- Existing independent site/pool/path/binding/state verification after the command, mutation intent, leases, and uncertain-recovery protections unchanged. Existing unresolved attempt evidence never cleared automatically.

## Evidence and acceptance
11 integrated source guards passed; 20 synthetic C# fixture cases added to tests/IisSafety.Tests (not compiled/executed; no SDK). Windows PowerShell and actual IIS not run. No deployment, database, password, filesystem payload or recovery-marker modification by agent. NSPOffice unchanged.

Run Release build and IisSafety.Tests on the isolated Windows test environment. Test real first-use progress, valid success and readback, mixed genuine error, nonzero exit, timeout and missing/incorrect ID. For the failed owner attempt, inspect the new Diagnostic Bundle and error report and read-only inventory before any retry or recovery. In particular establish site/pool, actual physical root and port, journal ownership and whether mutation completed. Do not blindly clean IIS, remove recovery markers, or adopt existing objects. Different failed attempts' elapsed times are not equivalent performance measurements.
