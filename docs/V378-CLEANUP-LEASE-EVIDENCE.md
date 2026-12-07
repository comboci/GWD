# V378 — refresh IIS evidence after yielding a cleanup lease

Previously ordinary artifact cleanup inspected IIS before the first
mutation loop. Later deletions reacquired the shared operation lease but
reused the first IIS inventory. The worker now refreshes IIS under each
new lease for up to 16 recorded entries and again before finalizing the
folder. It checks foreground demand, cancellation, ownership, recovery
and current policy per entry. Any occupied or unprovable target is retained.
LocalTest report-only and application-backup retention scope are unchanged.

The shared lease coordinates cooperating GWD operations. It cannot prevent
an unrelated IIS writer from acting during the current batch. No change
in actual cleanup time or foreground responsiveness has been measured.

Owner acceptance NOT_RUN: disposable Windows. Verify an IIS mapping change
between batches is observed before the next deletion, existing recovery
markers and unknown entries remain intact, pending foreground work can
preempt between entries, and logs distinguish a retained directory from
completed cleanup.
