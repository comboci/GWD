# V375 — safer file restore and compensation

The GUI and CLI share explicit application backup restore. The prepared
tree is checked against its selected backup inventory again after IIS
STOP and before overlaying the live data. The operation must not infer
a new trusted backup baseline from files that appeared in the working copy.

After a confirmed folder swap, verification and any necessary compensation
use their own recovery scope rather than a cancelled caller token. If the
candidate has restarted, compensation preserves supported live mutable
files before reactivating the original release, and refuses conflicting
evidence. If activation had not succeeded and another file or folder
occupies the IIS target, no unknown content is moved. Failed evidence is
retained for operator recovery. This is not a SQL restore.

Acceptance NOT_RUN: disposable filesystem/IIS scenarios for both backup
formats; changes to the prepared tree after STOP; cancellation before
and after swap; failed or interrupted second move; application data
written after Start before HTTP failure; conflicting data during
compensation. Verify the journal, retained folders and source data bytes.
