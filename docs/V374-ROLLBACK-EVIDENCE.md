# V374 — explicit automatic release rollback evidence

The displaced-folder, verified backup folder and versioned IIS path-swap
branches now use one observation policy after a successful filesystem/path
rollback. They record files restored before observing IIS/HTTP. A deliberately
stopped site or the existing no-HTTP policy does not yield an HTTP result.
A successful HTTP check without a supported release manifest records health
but not identity. When a manifest is present, the API and frontend identity
checks must both succeed before recording full verified evidence. A failed
identity check does not resolve the attempt. No additional recovery files,
root markers, data directories or other deployments are deleted.

Acceptance NOT_RUN: isolated site stress matrix for each of the three
rollback branches, covering an originally stopped site, successful HTTP
without a manifest, wrong manifest/release, unhealthy HTTP, and verified
API/frontend identity. Check the actual persisted recovery journal and the
availability of the retained recovery payload.
