# GWD-AUD-30 — Native cache policy (superseded output design)

Keep bin/obj, NuGet and SDK build server caches; do not clean before normal Build/Publish. The owner rejected retained Publish generations, receipts and archived payloads. AUD-40 replaces that experimental storage model with one temporary folder for Direct, removed at the end of the operation, or an explicit user destination for folder-only Publish. No persisted payload reuse. See [current contract](GWD-AUD-40-SIMPLE-PUBLISH-AND-COPY.md). Prior source commits preserve the historical design; no runtime validation has occurred.
