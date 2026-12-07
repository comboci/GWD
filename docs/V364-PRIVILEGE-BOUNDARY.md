# V364 — GWD-A01: separate standalone build privilege

Launching the published desktop executable normally opens Build Tools (standard
user), with Compile Only and Publish Only. These actions share the existing
native engines, do not load a deployment profile, and never request UAC.
The program rejects these public build-only entry points if its process
already has administrator rights, including standalone CLI calls from an
elevated terminal. Use a regular terminal for those operations.

Use **Open deployment tools as Administrator…** if you need the existing
administrative wizard. Windows prompts for elevation; no saved operation or
target is passed to the new instance. Declining UAC keeps the normal tools
open. Deployment pipelines may still execute preparatory builds inside the
explicitly elevated deployment session. V364 does not claim privilege
separation for those internal preparation steps: the durable target design
is an unprivileged artifact producer with an independently verified handoff
to the administrative activation host.

The existing shared app-data and checkout lock paths have not been moved.
If local folder ACLs prevent ordinary-user access, report it and verify an
approved local layout. Do not loosen permissions on an existing deployment
or recovery store as a workaround; this is a Windows acceptance test.

## Operator acceptance — NOT_RUN
1. Run the V364 EXE normally. Verify no UAC and inspect the desktop and actual
   SDK child tokens in an isolated checkout. Repeat for Compile and Publish.
2. Run the standalone commands from a normal terminal; then from an elevated
   terminal. The latter must refuse before compiler, checkout or output writes.
3. Decline the explicit UAC request. The normal launcher must remain usable.
4. Approve on a disposable Windows instance. Separately verify existing
   deployment/utility navigation, normal and elevated app-data permissions,
   shared checkout locking, and no deployment auto-start.
5. For all checks record exact EXE identity, account type and exit result.
