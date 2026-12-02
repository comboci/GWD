# V311 — one managed project profile catalog (candidate)

Parent V310: 2a61c27166b946ae6bd273cffb85f76002ad42a1.

- The Start Window and Recent Projects now use Profiles only. The previous automatic Projects directory is migration input, not a second catalog.
- A matching legacy profile is determined using application/site/target mode/host. The explicit Profiles file takes precedence; different settings and original bytes are preserved under ProfileArchive/DifferentSettings. Review the archived settings before deployment. Identical and legacy-only files migrate without overwriting an existing file; malformed readable legacy profiles are archived; unreadable originals remain in place.
- Delete Project removes only the managed profile by moving it to ProfileArchive/DeletedProfiles after confirmation. Rename changes only the profile filename. The currently open project is protected in Manage Projects.
- Opening external profiles imports a verified copy to Profiles; identical imports reuse the current profile; conflicting imports fail closed. Export Profile Copy is separate. Neither deleting nor renaming affects IIS, databases, source, deployment files, logs or backups.
- Explicit Save updates the selected canonical file, with concurrent modification detection; normal Deploy only rechecks the saved file. CLI shares the catalog and no longer synthesizes deleted projects from legacy settings. Profile filename is exposed as profileName for CLI selection.
- V310 Windows Build and contract job was PASS (0 warnings, 0 errors); isolated Portfolio IIS activation failed HTTP 404. V311 changes no deployment engine logic, SQL schema, HTTP binding or Portfolio source. V311 Windows build, profile migration fixtures and actual owner-machine migration remain pending CI / owner validation at source-edit time.
