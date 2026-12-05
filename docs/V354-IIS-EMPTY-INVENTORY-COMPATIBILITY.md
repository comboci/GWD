# V354 — Empty IIS inventory compatibility

## Reproduction
Owner screenshot on V353: Full IIS Deploy stops on list site /xml with a failed independent local proof. V353 wrongly requires redirection.config to have exactly one top-level element, whereas IIS documents configSections and configProtectedData alongside configurationRedirection. This is a confirmed source defect; the owner's actual configuration has not been captured.

Reference: https://learn.microsoft.com/en-us/iis/configuration/configurationredirection

## Change
Accept the documented metadata siblings while requiring one unambiguous local configurationRedirection with disabled shared configuration (the documented default is false). Reject duplicates, unknown siblings/attributes, external references, invalid flags, shared configuration, nonempty/ambiguous collections and changing configuration snapshots. Retain exact empty AppCmd envelope, original exit/stderr conditions, read-only proof and unchanged port/deployment safeguards. Independent-proof log messages now distinguish redirection, applicationHost, nonempty collection and snapshot-change failures without logging configuration values.

Regression cases cover all four empty inventory kinds with realistic redirection metadata, integration through ReadAsync, omitted enabled, existing sites and unsafe variants. Existing tests remain.

## Acceptance
Source review only; .NET SDK and Windows IIS unavailable in the authoring environment. Tests added, not executed. Candidate NOT ACCEPTED until built and exercised on Windows. Run tests/IisSafety.Tests with the required SDK, then recheck IIS and run Full IIS Deploy on the intended empty test host. Do not manually clear recovery evidence, bypass guards or repeat destructive cleanup merely to test this parser. If proof fails, record the new fixed diagnostic without sharing configuration secrets. No changes to database, NSP Office, port checking or V353 cleanup/service lifecycle.
