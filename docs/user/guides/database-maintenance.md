# Database Maintenance

Open **Settings → Database** to see how much space the M3Undle database uses and to give unused space back to the host.

## Why the file does not shrink after deleting a provider

Deleting a provider removes its channels and history from M3Undle's SQLite database. SQLite does not shrink the file when rows are deleted: the freed pages are kept on an internal list and reused for new data. The space is **reusable by M3Undle**, but it is **not returned to the host's disk** until the database is compacted.

After you delete a large provider, M3Undle shows a notice with a **Review database storage** link when at least 500 MB — and at least half of the database file — is reusable. Deleting a provider never starts a compaction by itself.

While that much space is reusable, a small **DB space reclaimable** chip also appears in the footer and links here. It disappears once the database is compacted, and it is never shown when there is nothing worth reclaiming. **System → Resources** has a **Database file** card with the same figures.

## What the page shows

| Item | Meaning |
|---|---|
| **Database file size** | Size of the database file on disk. |
| **Write-ahead log** | Size of the `-wal` file next to it. |
| **In use** | Estimated space holding live data. |
| **Reusable, not yet returned to the host** | Space freed by deletes. Compacting returns it to the host. |
| **Journal mode / Auto-vacuum** | Diagnostic facts about how SQLite is configured. |

These are page-allocation estimates, not per-table figures.

## Compact the database

Select **Compact database** and confirm. The button is disabled when there is no meaningful unused space. M3Undle then:

1. Checks that there is enough free disk space and stops before changing anything if there is not.
2. Saves a copy of the database under `/data/backups/` (a file named `m3undle-precompact-….db`).
3. Checks the database for corruption.
4. Rebuilds the database file and releases the unused space.
5. Checks the result again and reads it back through the application. On success the saved copy is deleted.

Compaction can take several minutes on a large database. The page shows the current step and elapsed time; SQLite does not report a percentage.

**While it runs:**

- Provider changes, snapshot refreshes, Series syncs, backups, restores and key rotation are paused or refused until it finishes. If a refresh or another of these is already running, compaction does not start — try again afterwards.
- Streaming only reads the database, so playback should continue. Stream health history is not recorded while the database is busy.
- Sign-ins and other changes that write to the database can wait or fail until it finishes.
- It cannot be cancelled once the rebuild has started. Stopping the container mid-rebuild leaves the original database intact, and the page reports the run as **interrupted**.

## Disk space needed

Compaction needs free space for the saved copy and for SQLite's rebuild, and SQLite builds part of the rebuild in its **temporary directory** — in Docker that is usually inside the container, not on `/data`. The required amount is based on the data actually in use, not the file size, so a mostly-empty 2.6 GB database needs far less than 2.6 GB. If space is short, the error names the volume and the amount needed. To move SQLite's temporary files to a larger volume, set the `SQLITE_TMPDIR` environment variable on the container.

## If a compaction fails

The page shows the failure under **Last compaction**. If the failure happened after the rebuild started, the copy saved beforehand is **kept** in `/data/backups/` and its path is shown. Restoring from it is a manual step: stop M3Undle and replace `m3undle.db` with the copy, or restore a regular [backup](back-up-and-restore.md). Delete the leftover `m3undle-precompact-….db` file once you no longer need it.
