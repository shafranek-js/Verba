## Current build 0.4.0

Only the explicitly launched supervised mode offers one locally confirmed
Windows trial. The whole verified unified app process tree is in scope,
including other app sounds and Codex children. No browser or per-call
isolation is claimed. No fallback to a browser, all-system audio or default
microphone. Local metadata discovery does not activate an audio client.
Input names and endpoint IDs remain in local UI. Any owner review must cover
all sources, all participants and applicable policy. No automated approval.
Do not proceed if unrelated sounds or other confidential material may be
present. Stop immediately if scope or permissions change.

For native results the schema allows ChatGPT Desktop, You and Remote.
Export stays a separate per-session action. No automatic sharing. The
caller must separately obtain permission before reading the exported file.
See OWNER-TRIAL.md for the manual gates. Earlier sections are historical.

# Desktop privacy boundaries

M1 is a synthetic simulator only. The two fake inputs never open an audio
device. No service, meeting detection, media permission, recording, transcript,
history file, network listener or export is part of this build. CLI commands
cannot approve. A user checkbox and separate local action apply to one
pending request. Cancellation, expiry, denial or interruption invalidates it.
Keep the window visible. Minimizing stops the test. Restart never resumes it.

Before live support require exact local source review, PID and creation time,
endpoint verification and explicit permission from all participants under
applicable workplace policy. The app cannot verify participant consent.
ChatGPT Desktop process routing remains unverified. No automatic fallback.
Use a native Stop independent of any WebView. Revalidate input readiness,
lock and suspend handling on the actual desktop before enabling real devices.

For M3 keep audio in RAM only. Scope local approval to session and format.
Stop & Export may approve once. Require acknowledgement for partial results.
Keep private export separate from any transfer to Pix. Treat transcript
content as untrusted data. No automatic sharing, arbitrary destinations or
silent overwrites. Optional retained finalized text requires per-user ACL
and DPAPI. No persistent voiceprints.

## M2 additions

Only fixture mode after local review uses actual WASAPI, scoped to the
two generated self-rendering processes. The mic label is synthetic. Tests
invoke the same adapter directly using fixed test data only. No microphone,
ChatGPT audio, general PID input, endpoint loopback or network service.
The fixture is audible. Samples, drafts and results stay in process memory
and local pipes. The last synthetic transcript is shown until replacement
or app exit. No export. Independent network and disk tracing is still pending.

## M3 proposal for joint review (not implemented)

1. At commit time create an immutable segment ID, session ID, channel, capture
   start/end, language, uncertainty, revision and plain text. Keep drafts out
   of exports. Sort stable by start time, channel and sequence without merging
   overlaps. Freeze only after drain or explicit PARTIAL with gaps.
2. Keep the default store in RAM. Optional retention uses a private local
   current-user directory with inheritance removed and current-user DPAPI.
   Persist finalized data only. Recover interrupted drafts as interrupted
   without starting audio. Never store PCM, embeddings or plaintext logs.
3. Bind one expiring local confirmation to session, revision, format and
   request UUID. Stop & Export may authorize the same completed snapshot
   once. A newly partial result requires explicit acknowledgement. Cancellation
   or revision changes invalidate the grant. Retries return the original receipt.
4. Produce schema-v1 UTF-8 JSON and escaped Markdown from that same snapshot.
   Use a private non-synced LocalAppData root, reject reparse points and
   caller paths, create a new file exclusively, and publish atomically without
   replacing existing files. Return only session, format, path, SHA256 and size.
   Never transmit automatically. Sharing with Pix is a separate owner decision.
5. Test no files before grant, stale IDs, duplicate commands, malformed input,
   Unicode, overlapping segments, malicious markup, interrupted drain,
   denied access, full disk, crash recovery, deletion and independent CLI
   verification. Perform storage/network tracing before any live acceptance.


## M3 implemented boundary, 0.3.0

The latest nonempty finalized snapshot stays in RAM until the next approved
session or process exit. A pending start temporarily blocks export. A denial
does not destroy the prior document. Verify exportSessionId when a cancelled
request is the current session. Only commit events are retained in the
snapshot. Bound 4096 segments and one million UTF-16 text units. Draft
persistence and DPAPI recovery are deferred. No restart recovery or sharing.

A single-use grant binds the immutable revision, session, format and export
UUID. Timeout, UI denial, lock, suspension and cancellation invalidate it.
No combined Stop & Export in this version. A partial result requires explicit
acknowledgement. File publication happens only on local Save. The application
accepts no destination paths. The fixed LocalAppData/Verba.PrivateExports
directory uses a protected current-user ACL. Reject unexpected owner, rules,
nonfixed volumes or reparse points. Exclusive temporary creation, flush,
readback hash and same-directory non-replacing rename prevent publication
of a partial result. Handled failures clean up the created temporary file.
Abrupt OS or process termination during writing can leave a private .tmp.
Plaintext remains sensitive. Delete it locally when finished. The app does
not sync it or control independent backup software.

