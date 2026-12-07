# V371 — GWD-A08 Windows acceptance coverage

The Windows workflow remains owner-triggered (workflow_dispatch), now with
the standalone source guard. No CI execution is implied. On an isolated
Windows machine build the CLI using the installed SDK, open an ordinary
terminal, and invoke tests/Test-V371StandaloneAcceptance.ps1 with -CliExe
pointing to the exact candidate CLI executable.

This script checks a single Compile Build and working directory, output
existence, static validation, initial and repeated Publish, preservation
when an unknown destination file exists, and evidence logs. No IIS, SQL,
deployment or source checkout changes. The script retains inputs and
evidence for review. GUI, mixed solutions, true child termination, cross-
window contention, multiple SDK pins, native MSBuild/Visual Studio parity
and dirty-worktree official packaging still require separate operator tests.
All execution results: NOT_RUN.
