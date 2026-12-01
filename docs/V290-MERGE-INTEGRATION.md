# V290 combined integration

Merge inputs: main 3a094c4d855f6bcd7ade18d208eaaef43bd7d705; diagnostic 94ab9160b1c50ef307407d0600934495cc81959f.

- Retain 290.0.0 version rather than downgrading to 269.0.0.
- Retain the V290 eight-page UI, bounded log behavior, worker offloading, and existing ReviewStageView lifecycle. Apply the diagnostic outcome banner and SMTP category changes to the current view and status handler.
- Import the six non-conflicting diagnostic files from the diagnostic branch by exact blob identity. Adapt the diagnostic smoke entry point and review lifecycle check to the V290 view.
- Preserve historical evidence and original exact-lineage checkpoint. Update current source contract only for the three intentionally changed protected files, and update source anchors for the Task.Run boundaries; do not treat these changes as runtime validation.
- The historical V290-R exact-lineage verifier remains for its original candidate SHA, not this later merge.

Build, Windows smoke tests, performance measurements, IIS/SQL acceptance, release and production deploy: NOT_RUN at integration. Run the existing current source guards and the diagnostic-findings test on an isolated Windows checkout. No production deployment initiated by this merge.
