# Artifact identity and download ledger (brief A1, A2, A5 remote receipts)

Branch `claude/tooling-artifacts`. No new packages, services or licenses.

## What changed

### One receipt for every download path
`VerifiedDownload` (now in `src/AgentDeck/ArtifactLedger.cs`) is the receipt for browser downloads,
`download_file`, `nexus_download`, release downloads and remote browser downloads. New fields:

- `Source`: the address without query string or fragment, so signed links and tokens are never stored.
- `Operation`: the id of the logical request that produced the file.
- `Device`: null for this PC, the paired device id for a remote receipt. `Path` is then a path on that device.
- `Identity`: `transport-only` unless a given SHA-256, a listed length or the exact requested name matched.
  `Describe()` says in plain words that a computed hash only proves the transfer, not that it is the right file.
  A remote receipt reads "Verified on device X, not transferred".

### Expected files and "not done"
`WorkspaceSession` keeps a task-local list of `ArtifactExpectation` (name pattern, optional SHA-256, optional length,
`AnyDevice`). `MissingArtifacts` matches expectations to receipts one to one (bipartite matching), so one file never
satisfies two expected items and a wildcard cannot steal the only file a named item needs. Only receipts whose file
still exists with the same length and full SHA-256 count (`ArtifactLedger.StillValid`).

- `release_download` declares its file name and checksum as an expectation.
- Free-form `browser_download` and `download_file` names do not: an agent's guessed name is not the person's
  requirement. With no declared expectation, a download task needs one valid local receipt (or, for a task routed to a
  paired PC, one receipt from any device).
- A remote receipt never satisfies a file needed on this PC.
- Objective retries reuse earlier receipts only after revalidation; a file deleted or changed since is owed again.
- A run that asked for a file and cannot show a valid receipt for every expected item now ends as
  `Needs review: download not verified` instead of `Completed`, and the Heads up names what is missing.

### Browser download operations (`MainWindow.Download.cs`)
- A request is (click or URL, page, folder, file name, checksum). An identical retry joins the pending operation and
  keeps its id; a retry may add a name or checksum, which then applies to the file.
- A different request on the same tab, even with the same click text, replaces the pending one. A late file that fits
  the replaced request is stopped and named in the reply; it is never credited to the new request.
- Approval runs with the operation. After approval returns, stop, tab close and task ownership are checked again.
- Bytes go to an operation-owned staging name (`name.agentdeck-<op>.ext`). The file takes its real name only after the
  name, checksum and archive checks, via `File.Move` without overwrite, so it never replaces a file someone saved
  meanwhile. A mismatching file is removed from staging; a later request never deletes an earlier saved file.

### HTTP downloads (`NativeTools.DownloadAsync`)
- The partial is keyed by owner (task session), source and name: `name.<key>.part` plus a `.part.json` record of
  source, ETag, Last-Modified and total length. No partial is shared across tasks or addresses.
- Resume only with `Range` plus `If-Range` (strong ETag or Last-Modified) and only when the 206 `Content-Range` start
  and total match and the ETag is the same. Anything else discards the partial and starts over once.
- 416 is handled once: one restart without a range, then an error. A wrong 206 likewise restarts once.
- A listed length (`expectedBytes`, used by Nexus) is checked before the file takes its name, replacing the old
  move-then-delete path.
- Concurrent writers of the same partial in one process are refused with "already being downloaded".

### Pre-existing bug fixed: a page closing its window closed AgentDeck
The WebView2 WPF control (SDK 1.0.4370.26) subscribes its inner `WebView2Base` to `WindowCloseRequested` and calls
`Window.InternalClose` on the hosting window. A page that ran `window.close()` closed the whole app, cancelling every
run; in `--browser-live` this showed as a hang at the `/closing` case. `KeepWindowOnPageClose` unsubscribes that one
handler by reflection. If a future SDK renames it, the method returns false and AgentDeck logs a warning; the
`--browser-live` closing check fails so the change is caught.

## Evidence
| Suite | Result | Level |
|---|---|---|
| `--artifacts` (new, `tests/AgentDeck.Smoke/ArtifactChecks.cs`) | 28 PASS, exit 0 | scripted unit + local fixture |
| `--browser-live` | 32 PASS, exit 0 (baseline 24 PASS then hang, exit 1) | real WebView2 |
| `--browser` / `--assets` / `--recovery` / `--arena` / `--routing` | 29 / 31 / 13 / 29 / 273 PASS, exit 0 (equal to baseline) | scripted + local fixture |
| `--providers`, `--team` | fail at the same point as baseline (timeout at ProviderChecks.cs:109; team 19,999-character case) | pre-existing, untouched |

## Limits
- `StillValid` hashes the whole file on each check; very large files cost a full read at handoff.
- Resume works within one task session only; a new objective attempt starts a download over.
- A remote receipt is the paired PC's own report. It is not signed and the file is not transferred or rechecked here.
- Late files after a stop, after a timeout and for a different request on the same tab are covered by real-WebView2
  checks in `--browser-live`. Cancellation while an approval prompt is open is implemented (state rechecked after
  approval returns) but not covered: the test harness approves through the trusted-site rule without a prompt.
- The partial lock is per process; two AgentDeck processes writing the same folder are not coordinated.
