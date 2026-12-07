# V376 — keep eligible backups selectable until retirement is armed

The application-backup worker previously created the retirement marker
in its first eligibility pass. If a build preempted the worker before
its second lease, or the worker was cancelled before touching the payload,
Restore already hid a still-intact backup.

The planning pass now leaves an unarmed backup selectable. The first
eligible file or empty-directory deletion validates the exact complete
inventory while holding the existing operation and target leases, then
durably writes the marker and progress receipt before mutating bytes.
Known resumed jobs must retain their exact prior marker. No pre-existing
marker is removed or silently reset by this change. A crash or I/O error
after arming remains fail-closed and needs normal evidence review.

Owner acceptance NOT_RUN: disposable Windows collections only. Check
cancellation and contention after planning but before first mutation,
changed/missing entries before arming, interruption immediately after marker,
and resume with a legitimate partial retirement. Verify that database backup,
recovery copies and the live IIS tree are unaffected. This change does not
relax retention days, Keep Previous, manifest checks or target isolation.
