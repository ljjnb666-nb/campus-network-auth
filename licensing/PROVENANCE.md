# P4.4 integration candidate

SDK sources copied verbatim from ljjnb666-nb/chezhi-license commit 57369b9097534530db1b018e2ff9adbaa24c6578, CI 46011524283 (10/10; actual Windows TLS fixture interop). Files: AuthorizationState.cs, WindowsDeviceKey.cs, DeviceEnrollment.cs, NativeLicenseClient.cs, LicenseCoordinator.cs.

This branch is a non-release candidate. The legacy default build is unchanged, and does not contain this integration. A separate explicit x64 candidate build with CHEZHI_LICENSED and generated CandidateTrust is required. No production trust values have been supplied. Do not ship either the legacy test build or this candidate as a licensed release. Card persistence, actual PostgreSQL interoperability, secure release distribution, existing-session renewal policy, full campus tests and elevated-helper admission review remain open.

GUI candidate guards shared manual/retry preflight, post-handoff launch and prepare. Restore/stop/exit/recovery unchanged. Direct privileged helper and core extraction threat boundaries require independent review before release. No offline grace; planned handoff can make authorization unavailable. User may recover official access. Current card is only held for this process and same-key activation is used for recovery; replacement UI not yet implemented. No actual network access tests in this commit.

## Card persistence increment (pending CI)
LicenseCardStore stores one separate current-user DPAPI record, domain-separated
by SID/registry path, device fingerprint and deployment scope. Protected DACL
and owner verification; serialized cooperating cross-session operations.
Explicit save after verified activation only; normal startup/reopen never
enrolls, never deletes corrupt data. Replacement resets the previous grant;
prior saved record is retained unless the new card verifies and user opts
to save. Explicit forget removes only the local card record, not CNG identity
or server binding. Same-user/admin and OS rollback outside local guarantees.
No offline credential, no card logs or command-line card. .NET strings and
native copies cannot be promised securely erased. Failed save does not
invalidate an already verified current grant. Retry after an initial failed
activation does not automatically persist the card; user can explicitly
replace/save via dialog. State/replace/forget tray entries are gated against
active task/service handoff. Existing-session periodic renewal policy remains
open. Runtime/UI tests still required.
Prior CI 46012569784: candidate x64 compile success, Linux/macOS audits
success; synthetic SBOM failed due to GitHub public API rate limit at
schema fetch; Windows job still running at verification time.

## Renewal and consent retry candidate
Prior 46013225140: actual x64 compile and DPAPI test steps passed; original
offline UI and lifecycle/stress (100 each), Linux/macOS and synthetic SBOM
passed; Windows full job incomplete at inspection. Existing UI tests exercise
the legacy build, not the licensed candidate.

Provisional policy: renew an established active session every 120 seconds,
temporary failure retry no sooner than 60 seconds, denial/security/local/
recovery/stopped states disable periodic retries. Scheduler is not a grant.
No automatic activation or enrollment from timer. Existing running session is
NOT automatically terminated on loss/denial/expiry; warning only and all new
connection/preparation/retry attempts need fresh online proof. This is a
non-release policy choice pending owner review, actual campus recovery tests
and a decision about ongoing-session enforcement. Server denial is generic,
not proof of a specific revocation. Network/power/stop invalidates outstanding
grant and result; re-observe local handoff after online prelaunch await.
Separate tray status is available even while connected.

Remember consent and card/fingerprint remain in memory for the same fixed
context after unsuccessful initial activation; next verified success saves.
Reset/replacement/forget/dispose clear pending buffer. Save already initiated
after verified success can finish during shutdown/invalidation; independent
worker-owned copy is wiped afterward. No claim of secure erasure of all
managed/native copies. No card persistence on failed verification. A failed
save retries only on later verified success. Current Windows test is a
scheduler unit regression, not full licensed GUI or server acceptance.

## Security boundary audit (candidate hardening)
Reviewed exact 7544bed (CI 46013818561 all four jobs passed). Confirmed
the original --admin-prepare entry calls ChangeService(true) independently
of the GUI coordinator, and the current core is embedded/extracted as an
independent executable. The licensed candidate now denies privileged prepare
at both CLI and service helper entry (28) and refuses service stop in the
GUI before confirmation/journal/mutation. No new bypass ticket or unchecked
IPC. Read-only ready observation still possible; restore unchanged.
This temporarily removes the licensed candidate's ability to stop an active
official service. Do not ship until privileged handoff and connectivity
policy are resolved. Original stable legacy build unaffected. A separate
resource-less compiled candidate executes exact deny/unknown CLI probes in
CI, never real service changes. Direct execution of an extracted core or
a modified/old binary is NOT solved by client-side licensing; server-side
control of a proprietary service or a different product boundary would be
necessary for strong enforcement against local owners. No DRM guarantee.

Card input now matches the 25-character issuer format and is canonicalized
before enrollment. Explicit replacement cancellation leaves previous
context intact; confirmed valid replacement resets it. Stale load-error
messages no longer override current online results. Connection/preparation
refuse concurrent license management; restore remains available. New
candidate compile/CLI probes and card format tests pending. Remaining:
real licensed UI/PG/TPM/campus acceptance, ongoing-session enforcement,
authenticated distribution, P5 capacity. No production release.

## Release boundary and negative runtime increment
Prior exact ce74666 CI 46016109429 4/4 PASS. Privileged prepare remains
disabled in licensed build. Restore remains subject to original SCM safety
checks, not license. No privileged handoff protocol or network bootstrap
implemented here.

Licensed production-shaped candidate now rejects all offline self-test
CLI commands, except the existing restore path; separate
CHEZHI_LICENSED_TEST compilation is CI-only and never packaged. The
negative-only fixture checks actual low-level core launch refusal without
authorization, real licensed WinForms launch refusal, cancellation, restore
button availability, tray and disposal, with no embedded core, DLL,
registry enrollment or service/network operation. The low-level LaunchCore
adds a second admission check for live auth before creating the process
and just before Process.Start. This is defense in depth inside the GUI,
not independent core enforcement, a cross-process proof, or DRM.

Candidate CI still builds and tests the legacy offline binaries but no
longer uploads them; only explicitly labeled non-executable evidence is
uploaded. Existing SBOM and manifest describe the legacy offline build,
not a licensed release. No historical artifacts removed, no stable main
change. Full positive licensed UI, actual server, TPM, elevated handoff
and bootstrap, existing-session policy, installation trust and direct
core threat model remain release blockers. Latest tests pending.

## Positive desktop licensing fixture
Exact prior 00f908d CI 46017274967: 4/4 PASS, including actual negative
WinForms fixture and non-executable artifact upload. New independent
Windows job checks out public SDK 57369b9097534530db1b018e2ff9adbaa24c6578,
verifies all five vendored source digests against it, rebuilds the native
DLL and loopback fixture, compiles actual DesktopLicenseGate plus modal
ActivationDialog, and runs real CNG/DPAPI/HTTPS tests. Fixture factories,
dialog automation and forced renewal scheduling compile only with
CHEZHI_LICENSE_UI_TEST (and SDK/card test flags); production-shaped
candidate build has none of those flags. No fake grant. Tests cover
activation on a pre-enrolled fixture, user-consented save, cancellation
of replacement, fresh validation after invalidation, actual renewal,
denied replacement preserves saved record, new gate instance reload
and validation, explicit forget and unchanged device. Hosted runner only,
random isolated registry profile, cleanup; no production trust/root
store changes, no core or SCM calls. No executable artifact. Exact
new CI pending. This is not full MainWindow positive authentication,
first enrollment confirmation dialog, actual PostgreSQL, reboot, TPM,
or real campus handoff. Privileged prepare stays disabled; production
release gates unchanged.

## P4.4 consolidated evidence review — 2026-11-27

Disposition: **CONDITIONAL_PASS for isolated engineering evidence;
HOLD for complete integration acceptance, merge and distribution.**
This is a source/log review, not a separate Windows rerun or an external
independent security certification. The review covers exact candidate
`1a163e1f5c9f907ba5ef73919818edcdd1f08933`, base
`bf7eb8aaf523c953a6b232290eb1adaa546d9ec8`. CI
[46027343488](https://github.com/ljjnb666-nb/campus-network-auth/actions/runs/46027343488)
completed 5/5; logs identify the PR merge checkout (35e96a8).
Earlier sections describe historical increments; this section supersedes
their pending-test and pre-enrollment statements, not release restrictions.

### Evidence ledger

- Windows build job 140602033984: resource-less x64 licensed compilation,
  denied privileged prepare/self-test commands, negative MainWindow/core
  admission, cancellation, restore control availability, tray/disposal,
  DPAPI roundtrip/tamper/identity/scope mismatch/forget, card format,
  injected-clock expiry/rollback/revision/denial and retry scheduling.
- Online job 140602034489: actual modal dialog plus pinned real Go DLL,
  CNG software provider, DPAPI, signed HTTPS loopback fixture. First
  enrollment through the dialog, test-only confirmation response, duplicate
  rejection, save/cancel/reload/forget/manual activation, fresh validation,
  renewal, denied replacement, dispatch-boundary invalidation/disposal,
  no stale-result save, pending intent/key exception faults, damaged record,
  lost/replaced key, same-process concurrent first enrollment.
  The five vendored source SHA256 comparisons remain mandatory; SDK pin
  57369b9097534530db1b018e2ff9adbaa24c6578 remains unchanged.
- Linux 140602034664, macOS 140602034279, synthetic SBOM 140602034436:
  success. Raw schema retrieval pins upstream commit and retains Git blob
  checks and negative controls. Windows schema verification also passed.
- Legacy offline UI/lifecycle suites: 11/11, 100 lifecycle cycles,
  100 measured UI stress cycles, 256 operation-matrix cases. These are
  regression evidence for the legacy build, NOT licensed positive UI tests.
- Workflow artifact 15212807435: upload allowlist is eight non-executable
  notice/evidence files; legacy source SBOM explicitly incomplete. No
  licensed release executable or signed release attestation produced.

### Remaining gates (do not waive on CI success)

| Gate | Required closure evidence |
| --- | --- |
| P4.4 positive MainWindow integration | Real authorization gate wired into actual main-window lifecycle with inert test core boundary; no real service mutation; observe positive admission, cancellation and stale-result denial. |
| P4.5 privileged boundary | Preserve denial of licensed privileged prepare until an independently reviewed authorized cross-process design exists. Restore/cleanup remain available. |
| Connectivity bootstrap and session policy | Explicit owner decision and authorized environment tests; no unauthorized access or automatic disruption. Current established sessions warning-only on expiry/denial; new operations require fresh online proof. |
| Production trust and distribution | Authenticated trust manifest, protected installation, pinned DLL/dependencies, licensed artifact SBOM, signing and reproducible package validation. Compile-only trust is unusable. |
| Real service integration | Approved live PostgreSQL-backed licensing environment, actual revocation/expiry, TPM-required failure without downgrade, process restart and recovery; loopback memory fixture is not evidence of these. |
| Local enforcement scope | Old/modified binaries, extracted core and hostile same-user/admin are outside current client-side boundary; do not claim tamper-proof DRM. |
| P5/P6 | Capacity, recovery, monitoring and authorized field acceptance before release. |

No code change in this review entry. No merge, release, service action,
production credentials or real campus test. Preserve Draft until remaining
gates are explicitly resolved. Subsequent changes require a new exact-head
CI/evidence review; the above evidence must not be attributed to future SHAs.

## P4.4 positive MainWindow evidence and P4.5 entry review

Exact 336b0886661b1db2992467d8457eb39d8d03149d CI
[46030388980](https://github.com/ljjnb666-nb/campus-network-auth/actions/runs/46030388980)
5/5 PASS. Online job 140612403290 checked out PR merge 547159a
against unchanged base bf7eb8aaf523c953a6b232290eb1adaa546d9ec8.
The actual MainWindow with a real isolated device/card context passed
online authorization, reached the offline-test refusal before launching
a real core, then passed stop invalidation, fresh verification,
suspend/resume and tray checks. Existing enrollment and lifecycle
fixture checks also passed. This closes the specific positive
MainWindow authorization projection test gap, not real core launch,
SCM mutation, network bootstrap, or full field acceptance.
P4.4 isolated evidence: CONDITIONAL_PASS; release HOLD.

### P4.5 boundary inventory and hold

Review of Program.cs: licensed CLI --admin-prepare and ChangeService(true)
already return 28; RunServiceAction refuses the licensed prepare branch
before service confirmation/journal/mutation. ChangeServiceUnderGate
previously depended on those callers for licensed refusal. The
ee66b85 change adds an independent refusal there before service
observation or mutation, plus direct negative probes and specific
error text. CI for that change remains pending. Legacy build and
restore paths retain their existing semantics.

Do not treat elevation consent, process-local Allowed, a process ID,
an arbitrary command line, user-owned files or the service journal as
an independently authenticated authorization. The journal is recovery
evidence only. The global mutation mutex is a serialization mechanism,
not an identity/authorization proof. Existing service executable
signature validation uses cache-only trust without revocation checks;
SCM observation and mutation are not atomic. These are explicit limits,
not verified exploits.

P4.5 acceptance must independently review:
- authorized operation and caller identity, including alternate-account
  elevation, process termination and concurrent invocations;
- fail-closed handling of missing, stale, repeated or malformed authority;
- no mutation or journal change after denied admission; bounded waits,
  correct recovery ownership and no destructive cleanup on failure;
- isolation of test hooks, protected installation and authenticated
  distribution; no secrets in command arguments, logs or recovery files;
- preserve official access restoration and approved recovery; no
  authorization bypass or unapproved real service action.

Use an inert test operation for cross-process validation; do not remove
the prepare refusal or test against a real campus service until the
authorized environment and policy have been explicitly approved.
No new handoff protocol is implemented by this entry. P4.5 remains open.

## P4.5 isolated engineering freeze and P4.6 entry

Exact dafe57103e4194adb0276c0cad2c2d707699a381, base
bf7eb8aaf523c953a6b232290eb1adaa546d9ec8, CI
[46035724970](https://github.com/ljjnb666-nb/campus-network-auth/actions/runs/46035724970)
5/5 PASS. Windows job 140630507221 checked out merge ad85fd6; actual
logs confirm concurrent CLI denial and isolated negative fixture
entrypoint restrictions, JOURNAL_FAILURE_RECOVERY_PASS cases=25,
real isolated process termination after pending commit, preserved
recovery responsibility and rejection of stale cross-process completion.
Boot evidence is injected, not an actual reboot. The journal tests
exercise cooperating writers; they do not authenticate hostile peers
or imply permission to alter a third-party service.

Disposition: freeze the defined P4.5 fail-closed and recovery regression
scope as CONDITIONAL_PASS. **Privileged admission remains BLOCKED**:
no authenticated cross-process protocol for real service mutation,
alternate-account elevation, authorized field environment or production
trust. No weakening of the prepare refusal. Do not repeat unchanged
isolated regression work as a substitute for closing this blocker.
No merge or release approval.

P4.6 entry: isolated non-release evidence staging now validates eight
fixed notice/JSON files, rejects invalid file types/reparse points,
uses a fresh separate staging directory and checks copy digests.
Success upload uses that directory instead of build output containing
executables. Failure evidence retains the preexisting explicit file
allowlist; neither path is a licensed package. New CI is pending.
This is a build isolation guard, not a signing or full provenance
verification scheme. P4.6 real release build remains blocked by
production trust, permission scope, signing, dependency evidence and
authorized environment acceptance. P5 standalone licensing service
capacity and recovery work can proceed independently of the client
privilege blocker.

## M12.2 desktop offline transfer preview

Vendored bridge and candidate/fixture SDK pin move together to
`f96f896bec4119a91c50a8f27577dcb9893aa90b` from server draft PR #18.
The four unchanged SDK source files still match that checkout exactly.
The old online ABI, online gate, updater permission requirements and all
privileged prepare/restore boundaries are unchanged.

The licensed candidate can export an ASCII-hex `.czrequest` (copy its
contents into the isolated owner preview), import the corresponding binary
`.czlicense`, and recheck a stored grant after process restart. Import
checks the pending nonce, signed deployment/device/expiry and existing
license ID and revision. Separate user/device/scope DPAPI state preserves
the active record when a modified grant is rejected and consumes the nonce
on successful import. Full-profile rollback and hostile same-user/admin
access are outside the guarantees. Clock rollback below the last stored
observation fails closed; expiration is checked by the pinned SDK.

`Allowed` still requires a live online grant. A validated offline file
does not admit launch/prepare and is not a release feature. Remaining:
securely bind the online revalidation to the same license (the offline file
has no card secret), implement bounded bootstrap admission and persisted
denial handling, and pass full authorized-campus and production migration
tests. Do not enable the isolated server development flag in production.

## M12.2 same-license revalidation bridge

The native SDK checkout pins, candidate manifest and verbatim managed
bridge now target server PR #18 commit
`5b9796393c268b4d4b8136fcf2400b30a940fe07` (upstream CI run
47115891486). The four other vendored SDK files match that revision
byte-for-byte. Desktop CI must independently rebuild and exercise the
pinned SDK; upstream success alone is not desktop acceptance.

The offline DPAPI store exposes a local same-license verification method
using a caller-provided V2 card digest. The method holds the existing
cross-process lease, persists the time high-water mark before checking,
and neither persists the digest nor changes the saved grant on mismatch.
It is exercised with the synthetic CNG fixture only; production card
normalization/digest acquisition and the runtime revalidation workflow
remain to be integrated. The live online admission gate is unchanged.

## M12.2 durable online denial checkpoint

The offline store can persist an explicit V2 denial against the exact
verified grant snapshot and local device/user/trust storage scope. V2
denial is generic; do not label it as proven revocation. The persisted
marker is written under the existing cross-process lease. Network
unavailability, retry, cancellation, local failure and success do not
write a denial marker. An existing marker is not cleared by such outcomes.
An independently verified replacement grant must have a strictly higher
revision to clear a persisted denial. The original v1 record remains
readable; a v2 record is deliberately rejected by older v1-only binaries.
The same-user/profile rollback limitations remain unchanged.

The hosted fixture injects outcome statuses after local CNG verification,
tests scope binding and idempotence, and checks the marker from a separate
Windows process. This is not an end-to-end authenticated server-denial
test. The runtime caller must serialize attempts and discard stale
results; this primitive does not yet subscribe to live online responses,
and it does not change online admission or privileged actions.

## M12.2 live online denial integration before offline admission

DesktopLicenseGate now derives an in-memory canonical card digest from
the existing saved or manually entered card, bound to the coordinator's
device fingerprint. Before an ordinary online attempt it captures a
verified offline grant checkpoint on a worker, if one exists and matches.
The existing V2 coordinator and online admission predicate are unchanged.
An explicit Denied completion in the same UI generation and coordinator
is recorded against that exact grant; a changed grant is not overwritten.
Transient outcomes and stale logical completions do not write a denial.
The digest is cleared on reset/disposal. A persistence failure is reported
without treating the denied request as successful.

Absent, expired, denied, unrelated or damaged offline records do not
block ordinary online verification; they cannot create an offline
admission. The existing hosted online and DPAPI fixture suites exercise
the two boundaries separately. A unified fixture with a real signed grant
and matching authenticated server denial, along with network recovery
and actual authorized campus acceptance, is still required. No bootstrap
admission or production change is introduced here.

## M12.2 offline admission and online recheck

The Windows candidate and its hosted fixtures pin server SDK source
`73e62cd482021f3d155353e6a569836093ba5499`. An imported grant must match
the selected card and prove possession of the enrolled Windows key.
The client can admit a protected software operation with that grant
after the V2 request reports an unavailable or busy service. Admission
is bounded by the signed expiry and a monotonic deadline. The launch
boundary rechecks the current DPAPI checkpoint under the store lease.
Campus authentication and the existing Windows permission checks still
run independently.

On first offline use, import the grant and enter the corresponding card.
Select the existing device identity created when exporting the request.
Remembering the card after a verified grant match allows subsequent starts
to load it silently. When switching cards, explicitly select the new card
in the tray. Interface changes and resume schedule a bounded idle recheck
using the loaded card. Active sessions continue to use the renewal timer.
Stop, exit and official-client recovery remain available.

DPAPI record version 3 fences an in-flight V2 attempt against the exact
grant before dispatch. A crash, cancelled lifecycle or unresolved
security failure keeps the offline record restricted until an authenticated
result or a newer signed grant resolves it. A successful response below
the signed offline revision is a security failure. An explicit V2 denial
restricts that card and revision without inferring revocation. When a
different signed card is imported, the previous card checkpoint is
archived before the active record is replaced. A later import for the
previous card still has to meet its own revision and denial checks.
DPAPI and the local time checkpoint cannot protect against restoration
of an entire older Windows profile or an administrator who controls it.

The isolated Windows smoke covers the desktop gate with real HTTPS,
Ed25519, CNG, the Go DLL and DPAPI. It drives service loss, online recovery,
authenticated denial, card switching and higher-revision recovery.
The same hosted job also drives the desktop gate across separate Windows
processes against the real PostgreSQL issuance transaction and V2 API.
The unified test signs the initial grant, verifies it offline, rechecks
online, unbinds the card in the database, checks durable denial and imports
a higher signed revision. Owner download, replay and transaction rollback
have separate PostgreSQL coverage. Acceptance on the target campus
network and production signing and deployment approval remain open.

### M12.3 V10 production issuance candidate alignment

The four active SDK source pins now reference
`7244e48170226a4224bd98f246a747366e7164c8` in ljjnb666-nb/chezhi-license
(PR #18). The previous pin `73e62cd482021f3d155353e6a569836093ba5499` remains
historical evidence. All five vendored managed SDK source blobs are
unchanged and match the new service commit byte for byte.
Service CI at the new pin: 47148370103, 47148370097 and 47148370236
(18/18 jobs successful). PostgreSQL 17 and 18 logs confirm V9-to-V10
upgrade, production-mode issuance in a disposable database, transaction,
permission and populated ledger recovery fixtures.

Re-run the Windows lifecycle against this exact pin, including the new
V10 schema. No client admission, SDK source, trust anchors or production
endpoint configuration are modified by the pin update. The production
issuance switch remains off on the phone. M12.2 cold-start PR #17 is a
separate integration gate; these pins do not assert a merged or deployed
server version.

### M12.3 integrated server release-candidate alignment

Active source pins now reference `a02d23f4f74704cacca2b179da275309c94848b7`, the joint V10
server and cold-start candidate on PR #18. The prior `7244e48170226a4224bd98f246a747366e7164c8`
remains historical evidence. All five vendored managed SDK blobs match
the new pin exactly. The service candidate passed 21/21 hosted jobs
(runs 47154577233, 47154577051, 47154576962, 47154577287). The deployment
fixture explicitly rejected missing restored offline ledger data, tested
the candidate schema guard before program switching, and passed V10
projection compatibility. Re-run the Windows lifecycle at this exact pin.
No change to desktop admission, network behavior, trust configuration
or release signing status. The server and client PRs remain unmerged;
physical device and authorized network acceptance remain pending.
