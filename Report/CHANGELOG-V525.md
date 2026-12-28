# GWD V525 — Standalone CLI reliability

- Fix CS1061 by exposing a non-serializable, read-only view of the existing settings fallback flag; reject unreadable settings before standalone artifact operations.
- Reuse the same persistent checkout lock files with an exclusive read handle when they already exist; do not truncate locks, change ACLs, remove recovery markers, or create a separate GUI/CLI lock namespace.
- Require real mount-manager volume GUID and registered mount-point evidence for path separation, including when a standard token cannot query the DOS-device namespace. Retain the existing alias guard when accessible.
- Package the headless CLI under `cli/` in versioned releases and record its DLL hash; the root EXE remains a GUI launcher. The wrapper will never fall back to the GUI.
- Add Windows acceptance fixture covering existing read-only lock, concurrent lease, retained recovery marker, unreadable settings, CLI JSON and native compiler exit, actual build/publish, and rejection of unsafe destinations.

No deployment, SQL mutation, or ACL expansion is performed by this change.
