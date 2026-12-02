# V310 acceptance checkpoint

This is a candidate source checkpoint, not a released/accepted executable. V309 CI run [46867726006](https://github.com/comboci/GWD/actions/runs/46867726006): Windows build FAIL (2 CS4007 in the new fixture); isolated IIS job FAIL at build. V308 build/workspace previously PASS, activation FAIL. Do not transfer earlier results to V310.

The following matrix records runtime status at source preparation, not inferred PASS. New synthetic smoke and source guards are registered in CI. Windows/owner infrastructure and live SQL/IIS are not available in the editing session.

| ID | Scenario | Runtime status | Candidate scope |
|---|---|---|---|
| 01 | Start Window | NOT_RUN | Implemented |
| 02 | New Project Startup | NOT_RUN | Implemented |
| 03 | Existing Profile Startup | NOT_RUN | Implemented |
| 04 | Recent Projects Inventory | NOT_RUN | Implemented |
| 05 | Recent Projects Refresh | NOT_RUN | Implemented |
| 06 | Invalid / Missing Profile | NOT_RUN | Implemented |
| 07 | Unsaved Project Switch | NOT_RUN | Implemented |
| 08 | New OFF | NOT_RUN | Implemented |
| 09 | Loaded ON | NOT_RUN | Implemented |
| 10 | Invalid Profile Block | NOT_RUN | Implemented |
| 11 | No Uncommanded Deploy | NOT_RUN | Implemented |
| 12 | Unified Global Settings | NOT_RUN | Entry point and existing editors |
| 13 | Project Settings | NOT_RUN | Implemented common fields |
| 14 | No Duplicate Settings Editors | NOT_RUN | Dependency menu consolidated; full UI audit pending |
| 15 | Global / Project Isolation | NOT_RUN | Global paths and policies no longer overwrite active override |
| 16 | Dependency Policy Persistence | NOT_RUN | Existing writer retained |
| 17 | Settings Save Cancel Recovery | NOT_RUN | Existing writer retained |
| 18 | Legacy Settings | NOT_RUN | Compatibility retained |
| 19 | Independent App Pool | NOT_RUN | Implemented |
| 20 | Site Name Isolation | NOT_RUN | Implemented |
| 21 | Pool Save / Load | NOT_RUN | Synthetic fixture added |
| 22 | SQL Detection | NOT_RUN | Synthetic fixture added |
| 23 | Local DB Detection | NOT_RUN | SQLite and Access synthetic fixture |
| 24 | No DB Detection | NOT_RUN | Explicit declaration |
| 25 | Empty Connection String | NOT_RUN | Unknown, not absence |
| 26 | Unknown DB Type | NOT_RUN | Explicit selection required |
| 27 | Occupied Port Warning | NOT_RUN | Synthetic evaluate fixture |
| 28 | Warning Cleared | NOT_RUN | Periodic recheck |
| 29 | Same Site Update | NOT_RUN | Synthetic evaluate fixture |
| 30 | IP / Host / Protocol | NOT_RUN | Conservative wildcard target, host distinction; full matrix pending |
| 31 | Port Revalidation | NOT_RUN | Preflight added |
| 32 | Unsaved Save Dialog | NOT_RUN | Review save |
| 33 | Cancel Save | NOT_RUN | Blocks apply |
| 34 | Save Failure | NOT_RUN | Blocks apply |
| 35 | Successful Save | NOT_RUN | Explicit further deploy |
| 36 | Existing Dirty Profile | NOT_RUN | Hash/save check |
| 37 | Complete IIS Inventory | NOT_RUN | Read-only plan |
| 38 | Cancel Cleanup | NOT_RUN | No apply |
| 39 | Backup Failure | BLOCKED | Destructive backup/restore transaction not implemented |
| 40 | Confirmed All-site Cleanup | BLOCKED | Apply intentionally disabled |
| 41 | Protected Paths | BLOCKED | No all-site deletion |
| 42 | Databases Preserved | BLOCKED | No all-site deletion |
| 43 | IIS Preserved | BLOCKED | No all-site deletion |
| 44 | Final Inventory Verification | BLOCKED | No all-site deletion |
| 45 | Missing IIS Site | NOT_RUN | Strict inventory absent |
| 46 | Missing App Pool on Initial Install | BLOCKED | Generic initial provisioning not implemented |
| 47 | No Previous Deployment | NOT_RUN | Informational result |
| 48 | Genuine IIS Failure | NOT_RUN | Fail closed |
| 49 | Unknown Inventory | NOT_RUN | Fail closed |
| 50 | Missing Fast Baseline | NOT_RUN | Explicit block |
| 51 | Full Deploy Fresh IIS | BLOCKED | Generic initial provisioning not implemented |
| 52 | Manifest Auto-detection | NOT_RUN | V309 contract retained |
| 53 | Correct Contract in Wizard | NOT_RUN | Fixed identity values |
| 54 | Real SQL Connection String | BLOCKED | Requires disposable SQL/IIS VM |
| 55 | Isolated Full IIS Deployment | NOT_RUN | Existing IIS fixture; real SQL VM blocked |
| 56 | SQL Schema 3 | BLOCKED | Requires real SQL |
| 57 | HTTP 5088 Health | NOT_RUN | Dedicated adapter |
| 58 | Fast Update | NOT_RUN | Dedicated adapter |
| 59 | Backup | BLOCKED | Real SQL VM |
| 60 | Rollback | NOT_RUN | Dedicated adapter |
| 61 | NSPOffice Port 80 Isolation | NOT_RUN | No owner changes, isolated acceptance needed |
| 62 | Existing Projects Regression | NOT_RUN | Existing CI suite |

Additional database requirements: SQL default/custom MDF/LDF selection and profile persistence, existing SQL placement preservation, local SQLite/MDB path save, missing MDB rejection, named connection rewrite, external path isolation, provider/ACL/backup checks. Synthetic fixtures added; real database/provider creation, schema, ACL and rollback NOT_RUN/BLOCKED. Missing MDB creation requires a valid application/provider contract or template; no empty fake database. Do not run destructive tests on production. Actual CI and owner acceptance must be attached before final release.
