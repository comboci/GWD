# GWD V350.0.0 — diagnostic candidate

- Save/replace managed project profiles after explicit confirmation and expected-file-hash validation. Verify the persisted project-only contract (global Build/Backup/Cleanup fields excluded; derived dependency settings canonicalized) before promoting the temporary file. Report differing field names, not values.
- Delete Project permanently removes the selected managed profile and its usage metadata, with no new archive and no success popup. Existing legacy-migration archives, IIS, source, databases, logs and backups remain unchanged.
- Record Compile Only attempts and completion in deployment diagnostics without reporting hosted IIS success. Preserve legacy stored/CLI mode identifiers.
- Enable native MSBuild console PerformanceSummary for the standard .NET build/publish pipeline, capture its bounded timing summary in performance reports and history, and include a text performance report in exports. Show read-only descendant process samples during quiet ten-second heartbeats. Samples are not exhaustive; inclusive/parallel timings must not be summed.
- No NSP Office changes, dependency policy changes, additional build command, IIS/SQL operations, or raw binlog export.
- Source changes and regression coverage only. Windows Build/GUI/runtime acceptance still required; not an accepted release.
