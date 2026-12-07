# V377 — physical IIS path protection during cleanup

Both cleanup inventory checks previously compared IIS virtual-directory
paths only by normalized path spelling. The target comparison now also
uses the existing fixed-volume physical identity check, and retains the
candidate when overlap cannot be ruled out. Unknown mappings are not
treated as safe deletes. Receipt, recovery marker and retention authorization
are unchanged. LocalTest report-only scope is unaffected.

This change covers path comparison at each existing IIS inventory check.
It does not establish that an independent IIS writer cannot change the
inventory after a check; cross-process inventory freshness remains an
explicit follow-up. Neither cleanup engine ran in this audit.

Owner acceptance NOT_RUN: disposable Windows with an isolated IIS inventory;
confirm identical and overlapping physical paths are refused, separate
fixed-volume paths still qualify under all prior gates, unknown aliases
are retained, and the local-test report-only policy does not need IIS.
