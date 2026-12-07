# GWD V385 — Project SQL Utility defaults and visible version

- A newly opened independent SQL Server Utility receives transient defaults from the selected SQL Server project's effective connection. The existing selected connection resolver reads appsettings.json, appsettings.Production.json and supported web.config declarations and validates the exact project target; explicit session credentials take precedence. No arbitrary connection key or another instance is guessed.
- Server, authentication, login, masked password and the declared trust-certificate setting are prefilled. Connection remains an explicit Connect / Refresh operation. The utility retains its existing encrypted transport policy and mutation gates.
- After the first successful Connect, select the exact project catalog only when the fresh inventory reports it accessible and ONLINE. If unavailable, leave the selection empty. Never select a fallback catalog. Subsequent refreshes retain existing independent behavior.
- Changing server, authentication or login discards the imported password and pending catalog. Password is not written to a profile, source file, log, or deployment setting; no reset, create, restore, or other SQL mutation is initiated by prefill.
- Missing, invalid or non-SQL project selection retains independent utility operation. An already open modeless SQL workspace retains its own independent target and editor; close/reopen for another project's defaults. The window title identifies the source of imported defaults until its connection identity is edited.
- Main form title/sidebar/content header and Open Project title/content heading use ProductInfo.DisplayVersion, derived from the assembly version in Directory.Build.props. No per-form numeric literal.
- V384 recovery, IIS and Build/Publish behavior are unchanged.

## Acceptance
Pure C# fixtures added to SqlStrategyTests; execution and Windows GUI acceptance NOT_RUN. Verify a Production SQL declaration, Windows authentication, explicit session override, no project, unsupported provider, missing credential, manual server/login/auth changes, accessible/unavailable catalog, no auto-connect, no saved credential, and both window headers. No operational database, IIS or deployment profile was modified.
