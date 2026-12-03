# GWD-AUD-20 — Standard .NET build contract

AUD-20 established the shared single-command Compile/Publish path. The current contract is [AUD-40 simplified standard Publish and copy](GWD-AUD-40-SIMPLE-PUBLISH-AND-COPY.md). The interim internal Publish generation API has been removed. Compile Only retains the selected dependency policy; folder-only Publish now requires an explicit new final folder. Build and runtime remain NOT_RUN.
