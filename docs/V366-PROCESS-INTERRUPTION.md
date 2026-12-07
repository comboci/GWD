# V366 — GWD-A03 process termination evidence

CommandRunner no longer performs a second, infinite output drain after
cancellable waiting. On interruption it requests best-effort tree stop
and observes root exit with one bounded wait. The result always separates
observed root exit from unverified descendant termination. This does not
introduce a Job Object or prove that detached children cannot continue.
Standalone source recovery behavior retains the existing marker on
uncertain supervision; no automatic retry or cleanup is authorized.

Operator acceptance (NOT_RUN, isolated Windows): compare high-output normal
completion, cancellation before launch, cancellation while a build is
active, timeout while redirected handles are still open, and root-exit
with pending descendant I/O. Verify the return, diagnostic status, marker,
checkout lock, and preserved native artifacts for each. Do not equate root
exit with complete child termination.
