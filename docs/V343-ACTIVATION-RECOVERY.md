# V343 — activation and recovery safety

A verified first-install target records its numeric IIS site ID immediately after successful creation verification, before the first STOP. Generic database preparation rechecks the stopped site, exclusive pool and configured physical path after recovery verification. Each STOP/recovery transition rechecks the owned target.

Portfolio activation rechecks the prior release manifest, site identity, state and provider/path contract after copying the candidate and before mutation. New write-ahead journals and terminal receipts use flush + no-overwrite rename. A result filename is insufficient: only matching HEALTHY, ROLLED_BACK_HEALTHY or ROLLED_BACK_STOPPED outcomes are accepted. An unverified NOT_ACCEPTED result, missing/corrupt result or mixed initial site/pool state blocks further activation until reviewed. Legacy successful journal pairs remain readable. Do not remove recovery evidence to bypass the gate.

SQL restore drill pins the approved backup bytes for SQL reads, requires a full COPY_ONLY checksummed backup, restores to a fresh restricted database and verifies the relocated data/log file inventory. No production cutover or DROP.

Run the new Windows synthetic journal tests and existing SQLite/recovery fixtures via the unchanged manual-only workflow when authorized. Linux policy oracles are not Windows acceptance.
