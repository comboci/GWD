# V292 — proactive read-only checks

Baseline: V291 main 0e196aa3eafbe66d933d4cf3dcdbdd338bf3b323.

- Source selection and reopening trigger the preflight; native watcher creation/disposal and filesystem discovery leave the WinForms thread. Watch coverage is established before the first full preview; the advisory preview scans relevant manifests and stops when the web project and frontend are located.
- Once current source evidence is accepted, the wizard starts independent local IIS, hosting/runtime, SDK, Node and SQL discovery in one bounded generation. The page no longer owns that generation. Navigating among pages does not cancel it; manual/Auto Deploy requests join the active matching scan, and results are reused for two minutes. Source/target changes and shutdown invalidate/cancel obsolete work.
- SQL administrative connection can be tested using a snapshot. Only an unambiguous single discovered local instance is auto-selected if no instance was chosen, and only unchanged successful evidence can be adopted; an explicit newer result takes precedence. No database preparation, installation, IIS mutation, package download or deployment is initiated speculatively. Deployment location still requires normal validation; local observations do not certify remote hosts.
- Authoritative source/target validation remains in the manual and automatic deployment flow and runs off the UI thread.
- Source structure checks are not timing measurements. Build, Windows UI/runtime, real IIS/SQL, cancellation under OS stalls and performance benchmark remain NOT_RUN at authoring.
