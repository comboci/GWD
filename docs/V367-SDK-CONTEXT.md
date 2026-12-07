# V367 — GWD-A04 align standalone SDK resolution

The repository/source trust root, lock identity and allowed output paths
do not change. SDK version resolution and the actual Compile Only and
Publish Only process now start in the directory containing the explicitly
selected solution/project. This matches the native CLI run from that
directory, without guaranteeing that an IDE using a different solution
or installed SDK selects the same host. Explicit classic build uses
the selected native entry directory. Direct/Fast and other deployment
profiles retain their prior working directories.

Windows acceptance, NOT_RUN: create isolated root/child SDK pins that
resolve to different installed SDKs, then compare the resolved version and
command working directory for a nested project, nested solution and root
project. Compare with CLI from the same directory and Visual Studio using
the same solution; separately confirm output protection and lock identity.
