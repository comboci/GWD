# V365 — GWD-A02 checkout ownership

Compile, Publish and direct checkout use a shared primary checkout identity:
the nearest Git worktree root determined by a marker without executing Git,
or the selected source directory for plain sources. Changing the project or
solution within that source no longer changes the primary lock. A secondary
legacy lock is held when distinct; both recovery marker kinds are checked on
both identities. No marker is deleted, adopted or rewritten. Stage-specific
workspace and output locks remain separate.

Scope: identical configured GWD app-data root and canonical checkout path.
This is not a distributed lock across machines, app-data roots or filesystem
aliases. Without a checkout marker, select the same source root in all tools.
Close old GWD processes before upgrading; the compatibility lock is not
proof that every arbitrary legacy alias or marker can be discovered.

Windows operator acceptance, NOT_RUN: run two V365 instances with a solution
and a member project, verifying the second refuses before tool invocation.
Repeat with one Compile and one Publish, separate unrelated checkouts, retained
old recovery markers and concurrent stable workspace operations. Verify
markers and untouched source/cache ownership after cancellation and restart.
