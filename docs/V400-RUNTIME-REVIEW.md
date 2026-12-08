# V400 — V399 Runtime Review corrections

Baseline: `b61981bf77013e814b2b58aa7e016cb9ce28e62e` (V399). Owner requested code + commit only; Windows build and runtime review are owned by the user.

- **V400-RR-01**: SQL workspace fills the remaining window; responsive header height instead of nested auto-size growth.
- **V400-RR-02**: Project SQL defaults: prefill masked credentials and inherit exact source transport only for the unchanged identity; retain explicit active utility session.
- **V400-RR-03**: Manifest-aware wrapped source detection and declared SQLite filename display; no implied absolute deployment file.
- **V400-RR-04**: Clear stale application identity and database/credential evidence on explicit source or startup change; infer new identity.
- **V400-RR-05**: Embedded ASP.NET Core, SQL Server and SQLite graphics; ASP.NET Core uses attributed community artwork.
- **V400-RR-06**: Nonblocking source SQL advisory in Compile Only, server/catalog diagnostics, retry failed checks, preserve compile independence.

Acceptance (not executed): select Portfolio Builder, confirm `PortfolioSqlite`, SQLite and `Portfolio.db` without inventing a physical path; switch to NSPOffice and verify application name, exact SQL connection defaults, separate server/database status; check disconnected and connected SQL utility at 100%, 125% and 150% DPI and narrow/wide form sizes; verify Compile Only can proceed while SQL check is pending or fails. Confirm no passwords in logs, project JSON, or cross-target credential reuse. Review source and Production configuration, not another running application's session. When no source is selected, credentials cannot be inferred. No database or IIS mutation or Windows build was executed. A successful source change does not prove that the real Windows SQL instance is reachable. The local Portfolio source could differ from its repository main. ASP.NET Core community artwork attribution is included in the project. Other unbundled technology images fall back to existing text badges/names.
