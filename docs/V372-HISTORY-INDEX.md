# V372 — GWD-A09 partial: avoid sorting on each history page

V3 of the disposable index writes the chronological order once when built
or appended, verifies that order on read, and eliminates a full sort and
sorted copy on each page. The pager skips preceding equal-time groups while
preserving their original order. V3 reads the original JSONL to rebuild;
it does not alter/delete the original or the V2 sidecar.

The historical prefix is still hashed. Equal byte length and timestamp do
not disprove a replacement or in-place edit. This item remains OPEN for I/O
reduction with equivalent integrity evidence; no measured latency or memory
claim. Windows test NOT_RUN. Check first/last page, equal timestamps across
page boundaries, append, truncate, replacement, damaged sidecar, cancelled
load, and parity with the unindexed fallback before acceptance.
