# V370 — GWD-A07 do not guess the compiler output folder

A compiled project can mention outputs of its dependencies, frameworks or
platforms. The launcher only offers Open build output for an unambiguous
single-project directory when the selected project's native log identifies it
and its existing files are within the selected project and source. No output
is guessed for solution, npm or static operations, multiple directories or
lost preview data. User-defined outputs outside the selected project remain
available in the original native log but are not opened automatically or
presented as verified. This is source-side filtering, not a new MSBuild
output receipt format.

Windows acceptance (NOT_RUN): build a project with an out-of-order referenced
project, a multi-framework project, an ordinary SDK project and a solution.
Check before/after paths for a cancelled/failed build and successful rebuild.
