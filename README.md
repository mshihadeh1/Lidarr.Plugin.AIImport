# Lidarr AI Import v3.0

Standalone AI-assisted strict-hardlink imports for **Lidarr 3.1.2.4913**, with optional unattended MusicBrainz-backed YOLO mode.

The plug-in runs inside Lidarr. It matches failed downloads against Lidarr/MusicBrainz metadata and uses Lidarr’s native import pipeline with strict hardlinks. No companion service or additional Lidarr credentials are needed.

## Safety model

- Exact Lidarr compatibility: `3.1.2.4913` only.
- The LLM may rank only candidates supplied by Lidarr or the bounded MusicBrainz resolver; returned IDs and relationships are revalidated. Confidence is advisory and never authorization.
- Source-to-track mappings are independently checked for valid IDs, ownership, source freshness, and destination conflicts.
- Missing artists/albums are added only through Lidarr's metadata services. Exact tag MBIDs take precedence; YOLO search fallback is bounded, cached, rate-limited, and rejects hidden or ambiguous edition sets.
- Discovery is read-only.
- Approval is expiring, single-use, and bound to the current source/Lidarr state.
- Execution revalidates the plan immediately before submitting it to Lidarr.
- The packaged native helper is SHA-256 verified, copied into a sealed anonymous `memfd`, and executed through `/proc/self/fd/4095`.
- Native authorization binds the source device/inode/metadata, destination root, Lidarr IDs, and expiry.
- Copy fallback is forbidden. Cross-device imports fail rather than copying.
- If post-link validation fails, the helper fails and retains the created hardlink for inspection rather than risk deleting a concurrently replaced file. Do not retry automatically.
- Success requires native-transfer, Lidarr command, history, track-file, and track-binding reconciliation.
- Workflow state is stored beneath `<Lidarr app data>/ai-import`.

## Requirements

- Linux x86-64.
- Lidarr `3.1.2.4913` from the plugin-capable branch/image.
- Download and library paths visible to Lidarr on the **same filesystem**.
- An OpenAI-compatible chat-completions endpoint.
- A saved `AI Import` Connect provider in Lidarr.

Before execution, these Lidarr Media Management settings must be exact:

- **Copy Using Hardlinks:** enabled
- **Use Script Import:** enabled
- **Script Import Path:** `/proc/self/fd/4095`
- **Set Permissions:** disabled
- **File Date:** `None`
- **Import Extra Files:** disabled
- **Write Audio Tags:** `No`
- **Scrub Audio Tags:** disabled
- **Embed Cover Art:** disabled

The plugin checks these settings again before authorization and command submission. A mismatch fails closed.

## Installation

### From a GitHub release

Install `Lidarr.Plugin.AIImport-v3.0.2-dev.net8.0.zip` through Lidarr's plugin support, then restart Lidarr.

### Manual installation

1. Extract these four files into:

   ```text
   <Lidarr app data>/plugins/mshihadeh1/Lidarr.Plugin.AIImport/
   ```

   - `Lidarr.Plugin.AIImport.dll`
   - `lidarr-hardlink-import`
   - `LICENSE`
   - `SOURCE.txt`

2. Set the helper executable:

   ```bash
   chmod 0555 <plugin-directory>/lidarr-hardlink-import
   ```

3. Restart Lidarr.
4. Confirm **System → Plugins** reports `AI Import` version `3.0.2.0`.
5. Configure the exact Media Management settings listed above and restart Lidarr once more.

## Configure the LLM endpoint

In **Settings → Connect**, add and save **AI Import**. Configure:

- API base URL, such as `https://api.openai.com/v1`
- API key
- Model
- Temperature
- Request timeout
- Maximum output tokens
- Optional custom system prompt
- **Disable Model Thinking** for compatible Qwen/llama.cpp endpoints

- **Untracked Download Folders** (optional): absolute folders scanned for albums downloaded outside Lidarr; separate multiple folders with a pipe, comma, or newline. The 25 newest album folders are scanned per discovery. Each root must live on the same filesystem as the destination library root for hardlink import.
- **YOLO Mode** (optional): standing authorization for unattended discovery, MusicBrainz resolution, library addition, internal approval, strict-hardlink execution, and reconciliation.
- **YOLO Root Folder ID**, **Quality Profile ID**, and **Metadata Profile ID**: required explicit destinations when YOLO is enabled. The plugin never chooses first/default destinations.
- **YOLO Scan Interval**: periodic untracked-folder discovery interval, from 5 to 1,440 minutes.
- **MusicBrainz Candidate Limit**: maximum number of structurally plausible editions fetched in full. The resolver fails closed rather than truncating plausible editions.
- **Prefer English MusicBrainz Titles**: enabled by default; ranks otherwise equivalent English/Latin-script album and track titles first without overriding identity or import-safety validation.

Use **Test** before saving. Endpoint credentials remain in Lidarr's provider settings and are not included in workflow state, prompts, action responses, or logs.

## Using the workspace

Open **Settings → Connect → AI Import → Open AI Import Workspace**. **Activity** shows what the server is doing, including checks that prevent a duplicate import. **Imported** shows the plug-in’s audited import history and rollback controls. There is no per-album approval step in the workspace. In unattended mode, the plug-in revalidates and submits each eligible album as soon as its scan finishes, rather than waiting for the entire queue. It waits for verification before moving on. After exact reconciliation verifies every source, the plug-in removes the finished entry from both Lidarr Activity and the download client without deleting source data. Pending or indeterminate outcomes are rejected from later unattended batches rather than resubmitted.

With unattended import enabled, the plug-in verifies existing imports before matching the remaining source files. The model selects from actual MusicBrainz/Lidarr candidates. The plug-in rechecks source identity, destination, and ownership before running Lidarr’s import command. It clears a tracked download only after verifying every source, removes the completed download-client entry without deleting its data, and records the cleanup outcome. Rollback is limited to the plug-in’s recorded library hardlinks and matching track-file records, not original downloads. An unknown execution outcome is rejected from unattended import and may be reconciled, but it is never resubmitted automatically.

## Previous releases

v1.1.1 excludes both Lidarr's null-identity existing-library decisions and source rows proven already imported. Suppression requires one matching import-history event, matching current track-file and track bindings, matching quality/size/flags, and identical source/destination device and inode. Contradictory evidence is excluded from approval and shown as requiring reconciliation. The plugin does not delete or clear Lidarr Activity entries; stale rows may remain visible in Lidarr while the plugin ignores them. For an explicitly human-reviewed proposal, Lidarr must still accept the exact source, artist, album, and release without rejections, but its automatic track guess no longer overrides the user's separately validated track selection. Run **Discover** again after upgrading; do not reuse an older analysis.

v1.1.2 accepts Lidarr's authoritative review when it returns each approved source exactly once plus unrelated existing-library rows with no download identity. Missing or duplicate approved sources and unrelated rows carrying a download identity still fail closed. Restart Lidarr and run **Discover** again after upgrading.

v1.1.3 narrows that exception to rows Lidarr explicitly marks as additional existing-library files, requires absolute unique extra paths, and revalidates the approved row's ID, path, download identity, size, quality, flags, and non-additional status after Lidarr review.

v1.1.4 lets a provenance-bound complete human mapping override only Lidarr's automatic tag-distance and track-completeness rejections. Import-safety and library-state rejections—including free space, existing imports, upgrades, root folders, and unpacking—still fail closed. Approval errors now identify whether source material, ownership, safety rejection, or automatic mapping changed.

v1.1.5 uses the same reconciled manual-import scan for discovery, human mapping creation, library addition, and approval. Stale Activity rows proven already imported no longer make a newly created human mapping immediately stale; contradictory evidence still fails closed.

v1.2.0 adds **Untracked Download Folders** to the AI Import connect settings. Configured absolute folders are scanned during discovery for albums downloaded outside Lidarr's queue—e.g. files landing directly in the qBittorrent download path (including names renamed by qBittorrent). An untracked folder is eligible when it contains no existing Lidarr track files, its files' tags resolve to at most one Lidarr album, and Lidarr's manual-import review (`/api/v3/import/manual/import`) already assigns the file set to that album. Discovery then reuses the existing verified-candidate pipeline (deterministic first, LLM ranking optional, manual mapping, expiring approval, single-use execution, and reconciliation)—no artist/album add and no manual import are required beforehand. Approval and reconciliation scope untracked sources by folder and album instead of download ID, and the execution payload submits an empty download identity for those files.

v1.3.0 introduced the original discovery-only YOLO mapping promotion. v2.0.0 replaces that behavior with explicit destination/profile configuration, bounded MusicBrainz search, autonomous internal approval/execution/reconciliation, periodic and blocked-download triggers, restart recovery, and serialized discovery. Filesystem, destination, ownership, source-freshness, hardlink-only, and post-import reconciliation protections remain mandatory.

v2.0.1 expands the bounded MusicBrainz resolver without weakening selection safety. It tries exact and normalized artist/title aliases with exact source track count, safely pages complete result sets up to 50 releases, strips obvious folder-only year/format suffixes for fallback search, and reports why resolution stopped. It also carries automated-override provenance for every complete unattended proposal so Lidarr's audited identification-only rejections do not block a fully verified mapping. The LLM still sees only real returned editions, the configured plausible-edition cap still fails closed, and all operational, ownership, destination, and execution rejections remain blocking.

v2.0.3 reuses an existing artist's root folder and quality/metadata profiles. Configured YOLO destination settings are defaults for new artists only. Lidarr detects each source file's actual audio quality from its filename, codec, bitrate, and sample size; the plugin preserves that exact FLAC, WAV, MP3, or other `QualityModel` through approval, import, and reconciliation. It retains v2.0.2's nullable MusicBrainz metadata handling and v2.0.1's bounded resolver.

v2.0.4 adds fresh continuous YOLO processing, durable import and cleanup history, exact hardlink rollback, verified Lidarr activity cleanup, and bounded retry of transient Lidarr SQLite busy errors during discovery.

v2.0.5 returns from a submitted YOLO import immediately instead of holding the browser request open while reconciliation polls. Background recovery continues exact reconciliation. A terminal Lidarr command with not-yet-visible history now remains pending for a bounded five-minute evidence window instead of being marked indeterminate immediately. Proxy HTML errors are reduced to a short readable message.

v2.0.6 makes interactive discovery a durable Lidarr server-side job. The initiating browser can close immediately; reopening the workspace from any device restores queued/running status and the persisted result. Manual, periodic, and tracked-download triggers share duplicate suppression. Restart-orphaned commands become indeterminate instead of retrying silently, and starting again requires an explicit warning acknowledgement.

v2.0.7 redesigns the workspace around **AI Import**, **Manual Review**, and **Import History** tabs. Durable server-owned stage and album progress survives browser closure. Import History exposes every audited plug-in import, exact source/destination and Lidarr evidence, and the existing fail-closed rollback that removes exact hardlinks and matching track-file records while retaining source files and library metadata. A durable stop request prevents further mutations. Submitted work continues through reconciliation or recovery, and unresolved outcomes remain indeterminate rather than being reported as safely stopped. Periodic and tracked-download triggers remain paused until the operator explicitly starts AI Import again.

v2.0.9 recovers imports after Lidarr purges their terminal command rows by requiring the same complete native, filesystem, history, track-file, and track-binding evidence used for ordinary reconciliation. This lets verified imports reach stale Activity cleanup without weakening command identity checks while the command row still exists. v2.0.8's exact hardlink suppression for rewritten history `droppedPath` values remains active; uncertain or conflicting evidence still fails closed and remains non-retryable.

v2.0.10 recovers legacy imports whose command rows were purged and whose historical source identity was rewritten only when unique album history, authoritative current track ownership, durable native authorization, and exact source/destination hardlink identity all agree. Repeated identical recovery warnings are suppressed. Running discovery now exposes durable read-only Manual Review previews, Import History presents concise summaries with expandable evidence, and complete rejection-free Lidarr import suggestions can bypass AI ranking. Rejected or ambiguous suggestions remain subject to ordinary matching and fail-closed validation; when AI is required it receives Lidarr's suggestions as context before MusicBrainz fallback candidates are considered.

v2.0.11 incorporates read-only production findings from v2.0.10. A legacy audit may use one unique album/track history event even when historical size, quality, flags, download ID, or source path were rewritten, but success still requires exact current track-file metadata and ownership, current track binding, durable native authorization, and source/destination hardlink identity. Duplicate recovery warnings are suppressed across host-created service instances, and running Manual Review previews remain visible while the scanner advances to later albums in the same snapshot.

v2.0.12 groups repetitive discovery notices into collapsible sections and keeps read-only Manual Review previews visible across internal fresh-snapshot YOLO passes. It prefers equivalent English/Latin-script MusicBrainz album and track titles by default. MusicBrainz matching now lets the LLM recognize equivalent editions despite punctuation, capitalization, Unicode, romanization, localization, country/date metadata, or small duration differences, while candidate IDs, exact track count, confidence, current-state mapping, approval, and hardlink reconciliation gates remain mandatory.



## Operational guidance

1. Try one non-critical failed album first.
2. Verify the source remains available to the torrent client.
3. Confirm source and destination share device and inode:

   ```bash
   stat -c '%d:%i %n' /path/to/source.flac /path/to/library/file.flac
   ```

4. Recheck the torrent before increasing usage.
5. Keep backups. The plugin is deliberately conservative but does not replace normal backup practices.

## Building

```bash
git submodule update --init --recursive
VERSION=3.0.2-dev ./scripts/build.sh
```

A dirty local verification build requires `ALLOW_DIRTY_BUILD=1` and intentionally does not claim a corresponding-source commit URL. Release packages must be produced from a clean tagged tree.

The release ZIP contains only the plugin DLL, native helper, GPL-3.0 license, and source notice.

## License

GPL-3.0-only. See `LICENSE` and `SECURITY.md`.
