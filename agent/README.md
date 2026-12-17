# ITCC agent (Windows): what runs on the office PCs

Written 10 Oct 2026 (task 0.3, "agent v0"; tool runner added the same day, task 0.4b; the per-user helper and consent, task 1.1;
own package downloads and job-level verify rules, task 0.5b; self-update and the MSI installer, task 0.6; Phase 2: Windows Update
collector and wu.* tools, the TPM-backed device key, a slower heartbeat on battery; then the server's Windows Update field names,
the ITCC mirror as a second package, runs cut to the server's lease with keep-alive progress). Part of the GOLDNET IT Control Centre; the design is `planning/06_AGENT.md`,
the server it talks to is `server/` (contract in `server/core/README.md`).

## In plain words

Two small Windows programs run on each office PC, as SYSTEM, started by Windows at boot, and a third in each signed-in
user's session:

- **ITCC Host** (`itcc-host.exe`, the only Windows service): starts the agent, restarts it if it stops (after 5 s, 30 s, then 60 s),
  and switches to a new agent version when one is waiting. If a new version has not reached the server within 5 minutes, it goes
  back to the old one by itself and writes down why (`versions\rollback.json`); the agent then tells the server (see *Self-update*).
- **ITCC Agent** (`itcc-agent.exe`, started by the host): once a technician has enrolled the PC with a one-time code, it
  - says "I'm here" to the ITCC server every minute, every two on battery (uptime, who is logged on, battery, whether a reboot is pending),
  - sends an inventory of the PC (Windows version, hardware, disks, network, installed apps, key services, hotfixes, TPM /
    Defender / BitLocker state, printers, user profiles, Windows updates waiting) whenever it changes,
  - asks the server for work and checks that the server's tool list (manifest) carries the server's signature,
  - runs the jobs it is given, up to 3 at once since 0.7.0 (never two installers or two jobs on the user's desktop together:
    *Jobs in parallel* below): only tools in that signed list, only scripts whose fingerprint (sha256) matches
    it, checks the result and whether the fix really worked, and reports both (see *How a tool runs* below),
  - downloads an app's own installer (MSI/EXE/MSIX) for an install job only when the signed list names that exact file and
    fingerprint (see *Own packages*), and updates itself only to the build the signed list offers (see *Self-update*).
- **ITCC helper** (`itcc-helper.exe`, started by the agent in every signed-in user's session, running as that user): the
  ITCC tray icon (*Fix a problem*, *Install an app*, *My PC*, *About ITCC*), the "May we...?" consent dialogs, small
  notifications, and the per-user part of a tool (see *The ITCC helper* below). It talks only to the agent, over a private pipe.

What it **never** does in this version:

- It **runs nothing that is not in the signed tool list**, and never a script whose bytes differ from it. There is no "run this
  command" path, for the server or anyone else.
- It **never runs a tool that asks consent without a fresh "Allow"** from the user it concerns, asked at the moment it would
  run (never remembered from an earlier job). "Not now", closing the dialog, no answer or nobody signed in = nothing runs.
- The helper runs **nothing the user, a web page or another program asks for**: only steps the agent sends it over its own
  pipe, and only scripts whose sha256 is the signed manifest's.
- It accepts no connection from outside: it only calls the server (HTTPS, outbound).
- It invents no data: anything it could not read is sent as `{"not_measured": true, "reason": "..."}`.
- It holds no passwords or server credentials. Its only secret is its own key, made on the PC: inside the TPM where it cannot be
  exported (`--key tpm`, see *TPM device key*), or protected by Windows (DPAPI, machine scope) and readable only by SYSTEM and Administrators. Every request is signed with that key; the server knows only
  the public half.
- It never uses `Win32_Product` (that WMI class makes Windows repair MSI installs).

## Build and test

Needs the .NET 10 SDK (any 10.0.x; `global.json`). Works on Linux: the Windows-only code compiles everywhere and runs only on
Windows (behind `OperatingSystem.IsWindows()`), and the tests use fakes.

```bash
cd agent
dotnet test                 # 367 tests (Linux or Windows; some run real PowerShell when pwsh / Windows PowerShell is there)
./build.sh                  # or .\build.ps1 on Windows [-Version 0.4.2] [-OutRoot <dir>]
```

`build.ps1 -Version <v>` builds the same source as another version (CI builds `<patch + 2>` into `$RUNNER_TEMP\dist-next` for the e2e
self-update test); `-OutRoot` writes `<dir>\<v>\` instead of `dist\<v>\`.

**Code signing (ready for the OV certificate, planning 9.5).** `build.ps1` and CI's MSI step dot-source `installer/sign.ps1`: when the
environment has **`ITCC_SIGN_PFX_BASE64`** (the .pfx with its private key, base64) and **`ITCC_SIGN_PFX_PASSWORD`**, `itcc-agent.exe`,
`itcc-host.exe` and `itcc-helper.exe` are signed before `SHA256SUMS` is written, and the MSI before its line is added, with the Windows SDK's
`signtool sign /fd sha256 /tr <RFC 3161 server> /td sha256` (timestamp server `ITCC_SIGN_TIMESTAMP_URL`, default
`http://timestamp.digicert.com`), then `signtool verify /pa`; a failure fails the build. Without the two variables the build prints one
notice ("Code signing skipped ...") and stays unsigned, as before. In GitHub: add both as repository secrets (Settings -> Secrets and
variables -> Actions); the workflow passes them only to the build and MSI steps. The .pfx is written to a temporary file for the signtool run
and deleted at once; **never commit a certificate or its password**. To make the base64: `[Convert]::ToBase64String([IO.File]::ReadAllBytes('goldnet-ov.pfx'))`.

The MSI is not part of `Itcc.sln` (WiX builds only on Windows): see *The MSI installer* below.

`build.sh` / `build.ps1` publish the three programs (agent, host, helper) for `win-x64` as self-contained single files (compressed; no .NET needed on the PC)
into `dist/<version>/` (version from `Directory.Build.props`), together with `install.ps1`, `uninstall.ps1`, the pinned
`Microsoft.WinGet.Client` module in `modules/` (when `installer/modules/fetch-winget-module.ps1` has fetched it; CI always does), ITCC's
private PowerShell 7 in `pwsh/` (when `installer/modules/fetch-pwsh.ps1` has fetched it; CI always does; `build.ps1 -NoPwsh` leaves it out,
for a build that is only uploaded for a self-update) and `SHA256SUMS` (every file, module and PowerShell 7 files included; CI appends
`ITCC-Setup-<version>.msi`).
The GitHub workflow `.github/workflows/itcc-agent.yml` runs the tests on Linux and Windows, builds on `windows-latest`, runs
`itcc-agent version`, `itcc-agent inventory` and `itcc-agent verify` there (proof the WMI/registry collectors and the
verification probes work on real Windows; the Windows test run also drives real scripts through Windows PowerShell 5.1), runs
`itcc-agent key-selftest --key tpm` and `--key dpapi` (a test key is made, signs, verifies and is deleted; a runner without a TPM
says "TPM provider unavailable on this runner" and passes), prints the updates section's Windows Update search (informational),
`itcc-helper version` (the WinForms helper starts; its version must equal the agent's) and checks that `itcc-helper run` with a
pipe name that is not the agent's refuses at once (exit 2), builds the MSI and installs, upgrades and uninstalls it on the runner (see
*The MSI installer*), and keeps `dist/` (with the MSI) as an artefact. The helper project targets
`net10.0-windows` with `EnableWindowsTargeting`, so it builds (not runs) on Linux; the Linux tests drive the helper's pipe side
(`Itcc.Shared/Helper`) as their fake helper.

Developer run on Linux against a local server (`ITCC_DATA_DIR=/tmp/itcc ITCC_DRY_RUN=1 node server/server.js`):

```bash
dotnet run --project src/Itcc.Agent -- enrol --code ABCD-EFGH --server http://127.0.0.1:8097 --env dev --insecure-dev-key --data-dir /tmp/itcc-agent
dotnet run --project src/Itcc.Agent -- run --data-dir /tmp/itcc-agent
dotnet run --project src/Itcc.Agent -- status --data-dir /tmp/itcc-agent
```

`--insecure-dev-key` keeps the key in a plain file (mode 0600) and says so loudly; it is for developer machines only. On Linux
every inventory section is reported as not measured.

## Install with the MSI (task 0.6)

As an administrator, on the PC (the code from ITCC, *Manage computers* → *Add PC*, valid 30 minutes):

```
msiexec /i ITCC-Setup-0.4.0.msi ITCC_SERVER=https://itcc.vcom.co.za ITCC_CODE=ABCD-EFGH /qn /l*v itcc-install.log
```

| Property | Meaning |
|---|---|
| `ITCC_SERVER` | the ITCC server's origin (`https://...`); needed with `ITCC_CODE` (the install is refused without it) |
| `ITCC_CODE` | one-time enrolment code; enrolment runs once, at a first install only (never on repair or upgrade); hidden from the MSI log. Without it the PC is installed but not enrolled: run `itcc-agent enrol` later |
| `ITCC_ENV` | `prod` (default), `staging` or `dev` |
| `ITCC_EXPECT_KEY_ID` | the server's manifest signing key id to check at enrolment (`--expect-key-id`) |
| `ITCC_PURGE` | `1` at uninstall also deletes `C:\ProgramData\ITCC` (device key, journal, logs); default: kept |

**Without typing the code (4 Dec 2026):** *Add PC* also shows an install link (`https://<itcc>/setup/<code>`, valid as long as the code)
once the owner has uploaded the MSI (`/api/v1/agent-installers`, server `modules/installers`). It downloads the same MSI named
`ITCC-Setup-<version>_<host>_<CODE>.msi`; double-click it (or `msiexec /i "<that file>" /qn`): with no `ITCC_CODE` the MSI runs
`itcc-agent enrol --from-msi "[OriginalDatabase]"`, which takes `https://<host>` and the code from the file name
(`Runtime/MsiFileName.cs`; a name without them installs unenrolled, exit 0, as before). Unsigned builds get SmartScreen's warning.
A failed enrolment fails the install (Windows Installer rolls it back). Upgrade: run the newer MSI the same way (no code): the PC keeps
its key and device id, the new version becomes current, the old version folder goes. Uninstall: *Apps* or `msiexec /x ITCC-Setup-<v>.msi
/qn [ITCC_PURGE=1]`, then retire the PC in ITCC. `install.ps1` (below) does the same steps by hand and stays for the test VM.

## Install on the Windows test VM (by hand, a technician)

1. In ITCC, *Manage computers* → *Add PC*: note the one-time code (valid 30 minutes).
2. Copy `dist\<version>\` to the PC, open **Windows PowerShell as Administrator** in that folder, run:
   `powershell -ExecutionPolicy Bypass -File .\install.ps1 -Server https://<itcc server> -Code ABCD-EFGH -Env prod`
3. The script checks `SHA256SUMS`, stops a running agent and its helpers, copies the files (`itcc-host.exe` in `C:\Program Files\ITCC\`,
   and agent, helper and host in `versions\<v>\`), sets the folder permissions, installs ITCC's PowerShell 7 (`pwsh\`, checked to start
   and to be the pinned version) and the bundled `Microsoft.WinGet.Client` module (`modules\`; a copy an older install left in Windows
   PowerShell's module folder is removed), enrols the PC (prints `device_id=...`), registers
   and starts the **ITCC Host** service (`sc failure`: restart after 5 s / 30 s / 60 s), and waits for the first heartbeat.
4. Approve the PC in ITCC. Within a minute its inventory appears.

The binaries are not code-signed yet, so SmartScreen/Defender may warn; that is expected for the pilot (planning 9.5).
Remove with `.\uninstall.ps1` (add `-KeepData` to keep the key and journal), then retire the PC in ITCC.

Commands on the PC (`C:\Program Files\ITCC\versions\<v>\itcc-agent.exe`): `status`, `inventory [--section apps]`, `version`, and for
a technician testing tools on the test VM (run in an Administrator prompt, so it runs as an administrator, not SYSTEM):

- `run-tool --name diag.services --version 1 [--params '{"services":["Spooler"]}' | --params-file p.json] [--offline]` runs one
  tool of the signed manifest now, without a job, with the same checks, environment, timeout and verification, and prints the
  result JSON (status, error, exit code, output, verify, stdout, stderr). Nothing is sent to the server. Without `--offline` it
  may fetch the manifest and download the script (signed requests, as the service does).
- `verify --rule '{"kind":"service_state","service":"Spooler","state":"Running"}'` (or `--rule-file r.json`) evaluates one
  verification rule on this PC and prints `{ok, detail}` (exit code 0 = ok).
- `update-check [--offline]` prints the agent build the signed manifest offers (`offered`: version, channel, files) against the
  running version (`update_available`), and the host's `current.json`, `pending.json`, last `rollback.json` and `committed.json`.
  Without `--offline` it fetches the manifest first (signed request). Changes nothing.
- `key-selftest --key tpm|dpapi` makes a test key (never the device key) in the TPM or with DPAPI, signs and verifies with it,
  checks a TPM key's private half cannot be exported, deletes it and prints the result (exit 0; also 0 with "TPM provider
  unavailable" on a PC without a usable TPM; 1 = keys can be made but do not work).
- `set-current [--version <v>]` makes `<v>` (default: this agent's version) the one ITCC Host runs (`versions\current.json`,
  drops a `pending.json`); the MSI's step, refused when `versions\<v>\itcc-agent.exe` is missing.

## Where things are

| Path | What | Who may read it |
|---|---|---|
| `C:\Program Files\ITCC\itcc-host.exe` | the host service (changed only by the MSI / install.ps1: a running service cannot replace its own exe) | Users read/run |
| `C:\Program Files\ITCC\versions\<v>\itcc-agent.exe` | each agent version (with that build's `itcc-host.exe` copy) | Users read/run |
| `C:\Program Files\ITCC\versions\<v>\itcc-helper.exe` | the helper of that agent version (the agent starts only its own version's) | Users read/run |
| `%LOCALAPPDATA%\ITCC\helper.log` | each user's helper log (what it did, UTC, rotated at 1 MB; no secrets) | that user |
| `%LOCALAPPDATA%\ITCC\run-<step>-…\` | a user step's `run.ps1` + `params.json`, deleted after the step | that user |
| `C:\Program Files\ITCC\versions\current.json` | `{version, previous, switched_at, trial}` | |
| `...\versions\pending.json` / `rollback.json` | a version waiting to be tried `{version, at}` / the last rollback `{from,to,reason,at}` | |
| `...\versions\committed.json` | the last version kept after its first accepted heartbeat `{version, previous, at}` | |
| `C:\Program Files\ITCC\pwsh\` | ITCC's private PowerShell 7 (7.6.6, Microsoft's portable zip, hash-pinned in `installer/modules/VERSIONS.json`): runs the `runtime: pwsh7` tools and the `winget_installed` check (backlog 2.10) | Users read/run |
| `C:\Program Files\ITCC\modules\Microsoft.WinGet.Client\<ver>\` | the bundled, hash-pinned WinGet module, for that PowerShell 7 (`PSModulePath` of pwsh7 tools); until backlog 2.10 it was in `C:\Program Files\WindowsPowerShell\Modules\`, where it cannot work as SYSTEM | Users read/run |
| `C:\ProgramData\ITCC\keys\device.key`, `device.pub` | the device key (DPAPI, machine scope) and its public half; with key type `tpm` only `device.pub` (the key is the TPM machine key `GOLDNET-ITCC-device-key`) | SYSTEM, Administrators |
| `C:\ProgramData\ITCC\state\key_problem.txt` | why the agent could not open the device key at its last start (absent = fine; `status` shows it) | |
| `C:\ProgramData\ITCC\state\agent.json` | server address, environment, device id, status, pinned server signing key, intervals | SYSTEM, Administrators |
| `C:\ProgramData\ITCC\state\last_ok_heartbeat` | unix time of the last accepted heartbeat (the host watches it) | |
| `C:\ProgramData\ITCC\state\manifest.json` | the last manifest that passed the signature check | |
| `C:\ProgramData\ITCC\journal\<job_id>.json` | each job: leased → started → finished / interrupted, and whether the server took the result | |
| `C:\ProgramData\ITCC\logs\agent.log` | the agent's output (rotated at 10 MB) | |
| `C:\ProgramData\ITCC\tools\<name>\<version>\run.ps1` | each tool script, kept only while its sha256 matches the signed manifest | SYSTEM, Administrators |
| `C:\ProgramData\ITCC\tmp\` | TEMP/TMP of every tool; each run's `params.json` in a `run-<job>-<attempt>-…` folder, deleted after the run | SYSTEM, Administrators |
| `C:\ProgramData\ITCC\packages\<item_id>\<package_file>` | own packages of catalogue items, kept while their sha256 matches (`.<file>.part` while downloading) | SYSTEM, Administrators |
| `C:\ProgramData\ITCC\packages\_agent\<v>\` | an agent build being downloaded (deleted once it is in `versions\<v>\`) | SYSTEM, Administrators |
| `C:\ProgramData\ITCC\state\agent_update_events.json` | which rollback / commit records were already reported | |
| `backups\` | empty until a tool uses it | SYSTEM, Administrators |

## How it talks to the server

- Every call but enrolment is signed: header `ITCC-Device: <device_id>;ts=<unix>;nonce=<base64url>;sig=<base64>` over
  `METHOD\nPATH\nsha256hex(body)\nts\nnonce`, ECDSA P-256 / SHA-256 in 64-byte IEEE P1363 form (`Itcc.Shared/RequestSigner.cs`,
  the same as `server/core/devsig.js`; the tests check it against a Node-made signature and the real server accepted it).
- The server address must be the origin only (`https://host`, no path), because the signature covers the path the server sees.
- Network errors and 5xx answers are retried with doubling backoff and jitter, at most 10 minutes apart. `clock_skew` → the agent
  reads `GET /agent/v1/time` and signs with the server's time from then on. `replay` → signed again with a new nonce.
  `410 retired` → the agent records it and goes quiet for good.
- Heartbeat every `heartbeat_s` (server's value, 60 by default, kept within 15..3600); on battery (the status it just sent has a
  battery with `charging: false`) every 120 s, or `heartbeat_s` when that is longer (`Heartbeat.IntervalFor`); inventory is collected every 15 minutes and a
  section is sent only when the server asks for it (its hash differs). Hash = sha256 of the section's canonical JSON.
- Manifest: the server's signing key is fetched once (`GET /agent/v1/signing-key`, over TLS) and pinned in `agent.json`; a
  technician can pass `--expect-key-id` at enrolment to check it. Only `ES256` by the pinned key id over the canonical JSON of the
  manifest without `signature` is accepted (`ManifestVerifier.cs`).
- Canonical JSON (`Canonical.cs`) is byte-identical to Node's `JSON.stringify` of an object built with sorted keys, including
  JavaScript's rule that integer-like keys ("9", "10") come first in numeric order. Limits: numbers are IEEE doubles as in
  JavaScript (integers beyond 2^53 lose precision), JSON text with lone-surrogate escapes cannot be parsed by System.Text.Json.

## How a tool runs (task 0.4b, `src/Itcc.Agent/Tools/`)

The job poller asks for work (`GET /agent/v1/jobs/next?wait=25&slots=3`), writes the job to the journal as *leased* and hands it to
the `ToolRunner`, which runs it on the thread pool; the poller asks again at once while fewer than `MaxParallelJobs` (3) jobs run,
and waits for one to end when all places are taken.

**Jobs in parallel (16 Dec 2026, 0.7.0, `Tools/JobLanes.cs`).** Before 0.7.0 one job ran at a time (`SemaphoreSlim _single`), so an
Office install held up a 5-second script for 15 minutes and more. Now a job's **lanes** decide what it may run beside: **install**
(installer tools, and ad-hoc scripts whose text names an installer: one at a time), **desktop** (`run_as` user or both: one at a time)
and **exclusive** (`sys.reboot`, `sys.signout_user`, `sys.agent_update`, ad-hoc scripts that restart or sign out: alone, and nothing
newer starts while one waits). The lists and patterns are the server's (`server/modules/jobs/lanes.js`; the shared cases are
`tests/Itcc.Agent.Tests/Vectors/job_lanes.json`), and the server leases by the same rules (README *Jobs in parallel*). The
`JobGate` enforces them on the PC too: a job takes its place after step 1's tool checks (name, version, sha256, params, script) and
before the consent question, and holds it until its result is reported (an agent update ends the agent before anything else
starts). Preparing a tool (manifest refresh, script download), package downloads and consent questions go one at a time across jobs.
`itcc-agent run-tool` uses the same gate. A job that waits for its lane logs "waits for a running job to end"; its time comes out of
its lease like consent and downloads do (the server seldom leases such a job: it applies the lanes first).

1. **Checks that need nothing to run** (the job ends at once, `started_at` empty, so the server may safely retry it):
   `not_after` passed → `expired`; a malformed `consent` (`bad_consent`) or `target_sid` (`bad_target_sid`) → `failed`; the tool name/version must be plain `[A-Za-z0-9._-]` text and **listed in the
   signed manifest with the same sha256** as the job (the manifest is fetched once more if not; still missing →
   `tool_not_in_manifest`); the params must pass the manifest's `params_schema` again (`bad_params`). What the job itself says
   about the tool (kind, run_as, timeout) is not signed, so the manifest's values are used. The stored manifest's signature is
   checked again every time it is read. When the params name a package (`package_file` + `sha256`), it must be in the signed
   manifest's `packages` with the same sha256 and file name (fetched once more if not): `package_hash` / `package_not_in_manifest`;
   a job that sets `package_path` itself is `bad_params`. The same for the second package, the ITCC mirror (`mirror_file` +
   `mirror_sha256` with `mirror_item_id`; `mirror_not_downloaded` when the manifest does not list it, `mirror_path` from the job =
   `bad_params`).
   **Then the user** (only when the job asks consent or the tool has a per-user part): the job's `target_sid`, else the user at the
   console; their helper is asked for consent **now** (see *Consent* below). Deny, timeout or nobody there = `declined_by_user`
   with the answer as evidence, nothing runs.
   **Then the packages** (if any: the job's package, then the mirror) are downloaded and checked (see *Own packages*); a failure
   ends the job here, `started_at` empty.
2. **Script**: taken from `tools\<name>\<version>\run.ps1` if its sha256 still matches, otherwise downloaded
   (`GET /agent/v1/tools/<name>/<version>`), hashed before it is written (`sha256_mismatch` = refused, nothing written), written
   atomically into a SYSTEM + Administrators folder.
3. **Run**: journal *started*, progress 10 % "starting" (a 409 here means the server moved the job on: nothing runs), then
   `%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File run.ps1
   -ParamsFile <tmp>\run-…\params.json` as SYSTEM (`run_as: system`; for `user` / `both` see *The ITCC helper*), in the tool's folder, with **only this environment**: `PATH` =
   `%SystemRoot%\System32;%SystemRoot%;%SystemRoot%\System32\WindowsPowerShell\v1.0`, `PSModulePath` =
   `%ProgramFiles%\WindowsPowerShell\Modules;%SystemRoot%\System32\WindowsPowerShell\v1.0\Modules`, `TEMP`/`TMP` =
   `C:\ProgramData\ITCC\tmp`, plus the plain Windows variables PowerShell needs (SystemRoot, ProgramFiles, ProgramData,
   COMPUTERNAME, ... : `WindowsPowerShellRunner.PassedThrough`). **A tool whose signed manifest entry says `runtime: pwsh7`**
   (backlog 2.10; none = `winps`) runs instead with ITCC's own `C:\Program Files\ITCC\pwsh\pwsh.exe` and the same flags, as SYSTEM only
   (`Pwsh7Runner`): the same environment except `PATH` = the pwsh folder first, then the system folders, `PSModulePath` =
   `C:\Program Files\ITCC\modules` (PowerShell 7 adds its own `$PSHOME\Modules`), `POWERSHELL_TELEMETRY_OPTOUT=1`,
   `POWERSHELL_UPDATECHECK=Off`; the same timeout, kill and caps. **Never a fall-back**: pwsh folder missing or incomplete (pwsh.exe,
   pwsh.dll, System.Management.Automation.dll, hostfxr.dll), pwsh.exe that does not start, or a .NET host failure exit code
   (0x80008080-0x800080FF) = failed **`runtime_missing: ...`** (checked before the script is even downloaded where it can be); `run_as`
   user/both with pwsh7 = `runtime_unsupported`; another runtime = `unknown_runtime`. The params file is ASCII (other characters written as `\uXXXX`),
   so PowerShell 5.1 reads it right in any code page; the output is read in the console's OEM code page. After `timeout_s` (from
   the manifest; 5 s .. 2 h; **cut to what is left of the server's lease**, see *The lease* below) the **whole process tree is
   killed** (`timeout`). stdout and stderr are kept up to 256 K characters
   each: the start and the end, with a note of what was cut in between, so the result line (always last) survives.
   **Output written just before a timeout kill may be lost on Windows**: Windows PowerShell 5.1 buffers redirected output inside
   powershell.exe, so lines it had not yet flushed die with the process (CI run 38035754598 saw an empty stdout; pwsh on Linux
   writes them through). A timed-out job's stdout is therefore not evidence of how far the script got: a long tool reports its
   steps through the progress route (job progress), not through stdout.
4. **Judge**: the last stdout line starting `ITCC_RESULT ` is the output. Exit 0 with a good line = ran; exit 2 = the tool's own
   handled failure (`exit_2: <its error>: <its message>`); any other exit code = `exit_<n>`; exit 0 with no or broken line =
   `bad_result`. A good output is checked against `output_schema` when the manifest carries it (`output_schema: ...`).
5. **Verify** (only after a good run), right away, on the PC, with **the job's own rule when the offer says `verify_source: "job"`**
   (a catalogue item's detection rule, which `app.install` / `app.update` / `printer.stage_driver` jobs carry; its detail then
   starts `job rule (catalogue item <id>): ...`), **otherwise the signed manifest's rule for the tool** (`verify_source: "tool"` or
   none: the offer's copy of the rule is ignored, it is not signed; no mark in the detail). `none` = no check (the job ends
   **Succeeded**, not Verified); `output_schema` = the result says `ok: true` and matches the schema; `service_state` (`service`
   or `service_param`); `registry_exists`, `registry_value`, `registry_version`, `file_exists`, `file_version`, `msi_product_code`,
   `printer_present`, `printer_driver_present` (`name` as Get-PrinterDriver shows it; read from WMI `Win32_PrinterDriver`, any
   environment), `winget_installed` (Get-WinGetPackage -Id <id> -MatchOption Equals in ITCC's PowerShell 7 with ITCC's module, never
   in Windows PowerShell, where the module refuses SYSTEM; without PowerShell 7 "not evaluable: runtime_missing ..."; `WingetCheck`),
   combined with `all` / `any`. Versions compare part
   by part as numbers (`25.00` ≥ `24.00`, `24.10` > `24.08`, `10.0` = `10.0.0.0`). A rule the agent cannot evaluate (unknown kind,
   a probe it cannot read, HKCU as SYSTEM, a version like "Unknown") gives `ok: false, "not evaluable: ..."`, never ok.
6. **Report**: the result goes into the journal (*finished*) **before** it is sent, so a crash after the run re-sends the real
   result. Then the log (`POST .../log`, stdout + stderr cut to 256 KB together) and the result (`POST .../result`, retried with
   backoff until the server takes it; a 409 `lease_lost` / `already_reported` drops it for good; otherwise it is kept and sent again
   every 5 minutes and at start-up). A result kept because the server could not be reached at all (network error, repeated 5xx) goes
   out at the **first job poll the server answers again** (`ResultReporter.ServerWasUnreachable`, `JobPoller.PollOnceAsync`), not at the
   5-minute resend: by then the job's lease could have run out on the server, which would refuse the result (`lease_lost`) and run the
   job again (found by tracing the e2e check E2E-9, server stopped during a job, 10 Oct 2026; `AgentFlowTests`). A result the server
   answered but refused (e.g. 404, 500) still waits for the 5-minute resend.
   **Secret output** (`Tools/SecretOutput.cs`; the server rule in `tools/README.md` "The key escrow"): for `bitlocker.backup_key`
   (by name) or any tool whose signed manifest entry says `secret_output: true`, the real result is posted **once, from memory**; the
   journal keeps only a redacted copy (`recovery_password` / `password` fields and anything shaped like a recovery password replaced by
   `[redacted]`, `redacted_on_pc: true`), the job log it posts has the `ITCC_RESULT` line replaced and passwords masked, and the agent's
   log never carries the output. If the server cannot be reached, only the redacted copy exists to send later, so the server's escrow
   refuses it and the job ends failed (run it again) rather than a key ever being written on the PC (`SecretOutputTests`). `run-tool`
   prints its result to the console of the administrator who ran it and writes no file. A restart while a tool runs leaves the job *started*: it is
   reported `interrupted`.

**The lease (checked in `server/modules/jobs/index.js`, 10 Oct 2026).** When the server hands out a job it sets
`lease_until` = now + the tool's `timeout_s` (300 when it has none) + 60 s (`LEASE_GRACE_S`); **progress posts do not extend it**
(`POST .../progress` only sets percent and message), and the sweep fails (or, for an idempotent tool, re-queues) a job still leased
or running after `lease_until` (`lease_expired`), after which this attempt's result is refused (409 `lease_lost`). Consent, the
helper's start and package downloads all happen inside that lease, before the tool's own clock starts, so a tool that used its
whole `timeout_s` after them would finish after the lease. The agent therefore **cuts the run's time limit to what is left of the
lease** (counted from when it received the offer, using the offer's `timeout_s`), less 20 s for the log and result
(`ToolRunnerSettings.LeaseGrace` / `ResultMargin`), never longer than the signed manifest's `timeout_s` and never under 5 s; a cut
is logged. A native WUA call cut short is reported `timeout` with the update `unknown` (it may finish on its own). **The server's
tool `timeout_s` must cover the whole run**, consent and downloads included: `wu.install` has 7200 (`tools/wu.install/1/tool.json`,
also the agent's 2-hour maximum), so a run that needs longer is cut at about 2 hours and the next `wu.scan` shows what landed.
**Keep-alive progress**: while any tool runs (native or script, SYSTEM or user part), the agent posts the last progress again
whenever none was posted for 4 minutes (`ProgressKeepAlive`), e.g. "installed 1 of 3: KB5044284 (still running, 24 minutes)", so
the server and the dashboard see a long `wu.install` or Office install alive at least every 5 minutes. It is one try each, does
not extend the lease, and stops at the first 409 (the run itself goes on; its result may then be refused). A repeat is always
the newest progress and never comes after the tool's end: the tool's own posts and the repeats go one at a time, and the run's
end waits for the keep-alive before the log and the result are sent.

Errors are always `code: detail` (the code first): `not_after_passed` (status `expired`), `bad_consent`, `bad_target_sid`,
`unsafe_tool_name`, `tool_not_in_manifest`, `bad_run_as`, `bad_params`, `unknown_tool_kind`, `unknown_native_tool`,
`unsupported_entry`, `runner_unavailable`, `download_failed`, `sha256_mismatch`, `lease_lost`, `timeout`, `exit_<n>`, `bad_result`,
`output_schema`, `agent_error`; packages: `package_hash`, `package_not_in_manifest`, `mirror_not_downloaded`, `package_too_large`,
`not_downloaded` (`run-tool --offline`); self-update: `version_not_offered`, `already_current`, `incomplete_build`, `too_large`, `install_failed`, `job_only`
(`run-tool` and `sys.agent_update`); with the helper: `deny` / `timeout` / `no_user` (status `declined_by_user`), `helper_unavailable`,
`helper_lost`, `helper_error`, `step_too_large`, `script_not_text`, `user_phase` (the user part of `both` failed), `helper_needed`
(`run-tool` and a per-user tool). Kind `native` tools are built into the agent: `diag.inventory_full` (collects every inventory section
and returns the section hashes and which sections were not measured) and `sys.agent_update {version}` (see *Self-update*). `run-tool` runs as the prompt's account, so it refuses a
`run_as: user` tool and runs only the SYSTEM part of `both`. On a developer machine (Linux) the same scripts run with PowerShell 7 (`pwsh`, `PwshRunner`) and every
verification probe answers "not evaluable".

## Own packages (task 0.5b, `Tools/PackageStore.cs`, `Tools/ResumableDownloader.cs`)

The runner contract for `app.install` (`tools/README.md`): when a job's params carry `package_file` and `sha256` (with
`item_id`), the runner, after consent and before the script:

1. checks the three hashes agree: the **signed manifest's `packages` entry** for `item_id` (`{id, sha256, size, filename,
   installer_type, test_only?}`; its `filename` must be the job's `package_file`), the **job's `sha256`** and, during the download,
   the server's **`X-ITCC-Sha256`** header. Any difference = `package_hash`, nothing runs.
2. uses `C:\ProgramData\ITCC\packages\<item_id>\<package_file>` as it is when its sha256 is already right (cached by hash);
   otherwise downloads `GET /agent/v1/packages/<item_id>` (signed) into `.<package_file>.part` next to it. A broken connection (or
   no byte for 60 s) is resumed with `Range: bytes=<what the .part holds>-` up to 5 tries with backoff; a 200 instead of 206 starts
   over; 416 deletes the .part and starts over. The manifest's `size` is the most it accepts (`package_too_large`, the .part is
   deleted). When complete it hashes the .part and only then renames it to the real name; a wrong hash deletes it (`package_hash`).
   The folder is SYSTEM + Administrators only (elevated, Windows).
3. passes the file's full path as **`params.package_path`** to the script (declared in `app.install`'s params_schema; the server
   never sets it, a job that does is `bad_params`). The script hashes the file again before it installs it.

**The second package: the ITCC mirror (Phase 2, `tools/README.md` "The ITCC mirror").** `app.install_m365` v2 uses the one
package slot for its configuration.xml, so the server's mirror of ODT's `setup.exe` comes as a second package: when the params
carry **`mirror_file` + `mirror_sha256`** (with `mirror_item_id`, a catalogue item id as text; the server fills all three from the
mirror item), the runner does steps 1 to 3 again for it: `GET /agent/v1/packages/<mirror_item_id>`, the same three-way sha256 check
against the signed manifest's `packages` entry, `mirror_sha256` and the header (`package_hash`), the same size limit
(`package_too_large`), saved as `C:\ProgramData\ITCC\packages\<mirror_item_id>\<mirror_file>` and passed as **`params.mirror_path`**.
A mirror the signed manifest does not list as the job names it (no entry after one more manifest fetch, another file name, no size)
= **`mirror_not_downloaded`**, nothing is downloaded and nothing runs (never a silent fall-back to the internet); one of
`mirror_file` / `mirror_sha256` without the other, or without `mirror_item_id`, = `bad_params`; a job that sets `mirror_path` itself
= `bad_params`. `mirror_item_id` **alone** is an ordinary parameter (teams.provision_new and office.gethelp_* v2 name their mirror
that way and get its file as their one package: `item_id`, `package_file`, `sha256` → `package_path`). Internally the runner
handles a list of `{item, file, sha256, param}` packages (`PackageSlot`, `PackageNeed.PathParam`), the job's package first.

Files larger than 50 MB post job progress at 25, 50 and 75 % ("downloading <file>: 25 %"), before the 10 % "starting"; a 409 on
one of those stops the download (`lease_lost`, nothing runs). Each milestone is posted at most once per download, also across
Range resumes and restarts (`DownloadMilestones` remembers the last one), as one try within 15 s: a lost milestone is harmless,
a retried one could reach the server twice (CI run 38049519345 saw 25 twice: the test server answered one request at a time,
so the 25 % post waited for the download it was part of; the fake server now answers each request on its own task). A failed download ends the job with `started_at` empty, so the
server may retry it; the .part is kept for the retry to resume. `run-tool` downloads the same way (`--offline`: only a stored file).

## Self-update (task 0.6, `Runtime/AgentUpdater.cs`, `Runtime/AgentUpdateEvents.cs`, `src/Itcc.Host/`)

**What the server sends.** The signed manifest's `agent` entry `{version, channel, files: [{name, sha256, size}]}` (the build
offered to this PC) and a job of the native tool `sys.agent_update {version}`. Build files are served at
`GET /agent/v1/agent-builds/<version>/<name>` (signed, Range, `X-ITCC-Sha256`).

**What the agent does** (`sys.agent_update`):
1. `version` must be plain text, not the running version (`already_current`), and **exactly the manifest's `agent.version`**
   (the manifest is fetched once more if not; still not = `version_not_offered`). `agent.files` must hold `itcc-agent.exe` and
   `itcc-host.exe` (`incomplete_build`); `itcc-helper.exe` is fetched when listed (a build without it gives users no helper).
2. When `versions\<version>\` already holds every file with the manifest's sha256 it is used as it is. Otherwise every file is
   downloaded (as packages: resumable, header and size checked, hashed) into `C:\ProgramData\ITCC\packages\_agent\<version>\`,
   copied into `versions\.staging-<version>-<random>\`, hashed again, and only then renamed to `versions\<version>\`. **A wrong
   or missing file leaves nothing in `versions\`** (`sha256_mismatch`, `download_failed`, `install_failed`).
3. writes `versions\pending.json {version, at}` and ends the tool with output `{ok, pending_version, from_version, channel, files,
   reused, at}`; the result is journaled and **posted first**; then the agent stops polling for work and **ends itself with exit
   code 75** (`AgentExitCodes.UpdatePending` = `HostDecision.UpdateExitCode`). A result that fails its own checks (output schema)
   removes `pending.json` again, so the host does not switch on a run the server is told failed.

**What ITCC Host does** (every 5 s, `HostDecision.Decide`, pure and tested):
- `pending.json` names a version whose `versions\<v>\itcc-agent.exe` exists and that is not current → while the agent that wrote it
  is still running and `pending.json` is younger than **2 minutes**, it waits (the agent is reporting); as soon as the agent has
  ended (exit 75), or after the 2 minutes (then the agent is stopped), it **switches**: `current.json = {version, previous,
  switched_at, trial: true}`, deletes `pending.json`, starts the new agent at once. An unusable `pending.json` is deleted.
- An exit code 75 is never counted as a crash (no 5/30/60 s restart delay).
- **Commit**: `state\last_ok_heartbeat` written after the switch (the new agent's first accepted heartbeat) → `trial: false` and
  `versions\committed.json {version, previous, at}`.
- **Rollback**: no accepted heartbeat within **5 minutes** of the switch → `current.json` back to the previous version and
  `versions\rollback.json {from, to, reason, at}`; the old agent starts again.

**How the server learns the outcome.** After every accepted heartbeat the running agent reads `rollback.json` and
`committed.json` and sends each record once as event `agent_update`: `{from, to, result: "rolled_back", reason, at}` (sent by the
old version, after the rollback) or `{from, to, result: "committed", at}` (sent by the new version). What was sent is remembered in
`state\agent_update_events.json` once the event queue has gone out; records older than 7 days are only remembered.

The service's own `C:\Program Files\ITCC\itcc-host.exe` is not replaced by a self-update (a running service cannot replace its
exe): the build's `itcc-host.exe` is kept in `versions\<v>\` and the MSI updates the service program.

## The MSI installer (task 0.6, `installer/wix/`)

`installer/wix/Itcc.Installer.wixproj` + `Package.wxs`, WiX v5 (`WixToolset.Sdk/5.0.2`, `WixToolset.Util.wixext/5.0.2`, pinned in
the project; the folder's own `Directory.Build.props` / `Directory.Packages.props` keep the C# settings out). Kept out of `Itcc.sln`, so
`dotnet build` / `dotnet test` stay green on Linux; WiX builds only on Windows. CI (`build-windows`, after `build.ps1`):

```
dotnet build installer/wix/Itcc.Installer.wixproj -c Release -p:ItccVersion=0.4.0 -p:DistDir=<abs dist\0.4.0> `
  -p:WinGetModuleVersion=1.29.380 -p:WinGetModuleDir=<abs installer\modules\Microsoft.WinGet.Client\1.29.380> `
  -p:PwshDir=<abs installer\modules\pwsh\7.6.6> -o <out>
```

→ `ITCC-Setup-<version>.msi` (per machine, x64, one embedded cab), copied into `dist\<version>\` and appended to `SHA256SUMS`.
CI then installs it on the runner (service running and automatic, `sc qfailure` 5 s / 30 s / 60 s, files, `current.json`, data
folders, the keys ACL, ITCC's PowerShell 7 (all its files there, `pwsh.exe` starts and says the pinned version, `pwsh.exe` inherits Users
read/run and no write), the module in `Program Files\ITCC\modules` and not in Windows PowerShell's folder), upgrades it to a test build of the next patch version (new folder current, old folder gone, data
kept), uninstalls it (service and `Program Files\ITCC` gone, also a version folder a self-update added; `ProgramData\ITCC` kept),
installs and uninstalls with `ITCC_PURGE=1` (data gone), and checks a code without a server is refused. MSI logs are kept as the
`itcc-agent-msi-logs` artefact.

What it lays down: `C:\Program Files\ITCC\itcc-host.exe` (the service: "ITCC Host", LocalSystem, automatic, started at the end
and stopped on upgrade/uninstall), `versions\<version>\` with agent, helper and host, `C:\ProgramData\ITCC\{keys, state, journal,
tools, packages, backups, logs, tmp}`, ITCC's PowerShell 7 in `pwsh\` (every file of the fetched zip, WiX `Files` harvesting) and the
WinGet module in `modules\Microsoft.WinGet.Client\<ver>\`. Permissions are set with **icacls in deferred custom actions**
(WiX's `WixQuietExec`, as SYSTEM, the same commands as `install.ps1`): `Program Files\ITCC` SYSTEM + Administrators full, Users
read/run; `ProgramData\ITCC` and its `keys`, `tools`, `tmp` SYSTEM + Administrators only (chosen over `PermissionEx` because the
commands are exactly the tested ones of install.ps1 and their output lands in the MSI log). Further deferred actions:
`itcc-agent.exe set-current --version <v>` (first install and major upgrade; a repair keeps a version the agent updated itself
to), `itcc-agent.exe enrol` (first install with `ITCC_CODE` only; the code is hidden from the log), `sc failure` (restart after 5 s,
30 s, 60 s, reset after a day), and at uninstall (not inside an upgrade) `rd /s /q` of `Program Files\ITCC\versions` (and of `pwsh`
and `modules`, should PowerShell 7 have left a file of its own there) and, with
`ITCC_PURGE=1`, of `ProgramData\ITCC`. UpgradeCode `{1E33D9F4-D767-4E51-87B3-D2027D298496}` (never change it); MajorUpgrade refuses
a downgrade. A major upgrade resets `current.json` to the MSI's version, even if the PC had updated itself to a newer one.

## The WinGet module and ITCC's PowerShell 7 (`installer/modules/`)

`Microsoft.WinGet.Client` (app.install / app.update and the `winget_installed` rule load it as SYSTEM; the WinGet CLI is not
supported as SYSTEM, and since backlog 2.10 it runs only in ITCC's PowerShell 7, because as SYSTEM it refuses Windows PowerShell 5.1)
is bundled, pinned in `installer/modules/VERSIONS.json` (version 1.29.380 and **the sha256 of its nupkg** as
the PowerShell Gallery serves it). `installer/modules/fetch-winget-module.ps1` downloads the nupkg, refuses it when the sha256
differs (nothing extracted), and extracts the module without NuGet's metadata into
`installer/modules/Microsoft.WinGet.Client/<version>/` (git-ignored). It is used instead of `Save-Module` because `Save-Module`
cannot check a pinned hash before it unpacks. `build.ps1` / `build.sh` copy it into `dist/<v>/modules/` (listed in `SHA256SUMS`),
`install.ps1` and the MSI install it to `C:\Program Files\ITCC\modules\Microsoft.WinGet.Client\<version>\`. To bump it:
fetch the new nupkg, hash it, change both fields in `VERSIONS.json`.

**PowerShell 7** (backlog 2.10) is pinned the same way: `VERSIONS.json` → `PowerShell` = version **7.6.6** (the current LTS line on 10 Oct
2026), the URL of Microsoft's portable `PowerShell-<v>-win-x64.zip` on the PowerShell GitHub release, its size and **sha256** (as in the
release's `hashes.sha256`). `installer/modules/fetch-pwsh.ps1` downloads it, refuses it when size or sha256 differ (nothing extracted),
extracts it into `installer/modules/pwsh/<version>/` (git-ignored), checks the core files are there and, on Windows, that `pwsh.exe` has a
valid Microsoft Authenticode signature and `pwsh.dll` the pinned version. The zip, not an MSI, because PowerShell 7.7+ ships no MSI and
ITCC's copy must not be the machine's PowerShell (no PATH entry, no update service, nothing under `C:\Program Files\PowerShell`). To
bump it: take the new release's win-x64 zip and its line in `hashes.sha256`, check the hash yourself, change version, url, size and
sha256, then run the MSI CI (it checks the file count and the version the installed pwsh.exe reports).

## Windows Update (Phase 2, `src/Itcc.Agent/Updates/`)

The agent talks to the **Windows Update Agent** (WUA) through its COM objects (`Microsoft.Update.Session`, `.SystemInfo`,
`.AutoUpdate`; late bound, `WindowsUpdateAgent.cs`). WUA downloads and installs only on the PC itself, never from another computer
(research notes 13), so this is the agent's job, as SYSTEM. Every WUA call runs on its own thread with a time cap; WUA cannot be
stopped part way, so a call still running when the time is up is reported as such (never as done) and left to finish.

**Inventory section `updates`** (also `wu.scan`'s output, plus `ok`, `scanned_at` and `count`). The field names of `pending`,
`last_scan_at` and `reboot_required` are **the server's contract** (`tools/README.md` "What the agent sends for Windows Update",
read by `server/modules/patching/updates.js`); `WindowsUpdateTests.Updates_section_has_the_servers_field_names_and_values`
checks every field of the server's documented sample, by name and value. The agent's extra fields stay.

| Key | What |
|---|---|
| `hotfixes` | `Win32_QuickFixEngineering` (as before) |
| `pending` | **a list**: the last search for `IsInstalled=0 and IsHidden=0 and Type='Software'`, at most 50, most severe first, then by title; per update `update_id` (WUA `Identity.UpdateID`), `title` (≤ 200 chars), `kb_ids` ["KB5044284"], `severity` (`MsrcSeverity` as Microsoft writes it: Critical / Important / Moderate / Low, or null), `categories` (names), `is_downloaded`, `reboot_required` (`RebootBehavior` > 0; null when WUA does not say), `is_hidden`, `last_deployment_change_time` (UTC ISO, null when WUA has none), and the agent's extras `max_download_bytes`, `min_download_bytes`, `is_mandatory`, `reboot_behavior` never_reboots / always_requires_reboot / can_request_reboot, `needs_user_input`. `{not_measured, reason}` before the first search ends or when it failed (reason with the WUA code, e.g. `0x8024402C WU_E_PT_WINHTTP_NAME_NOT_RESOLVED: ...`): the server then never counts the PC as compliant |
| `last_scan_at` | when the listed search ran (UTC ISO); `{not_measured, reason}` with `pending` |
| `pending_summary` | `searched_at`, `criteria`, `count` (all, not only the 50 listed), `downloaded`, `by_severity` {critical, important, moderate, low, unspecified}, `max_download_bytes`, `listed` / `truncated`; `refresh_failed` when a later search failed (the last good list stands) |
| `reboot_required` | **true / false** for the PC: true when WUA (`Microsoft.Update.SystemInfo.RebootRequired`) or the pending-reboot registry keys say so, false only when both were read and say no, `{not_measured, reason}` when neither could be read |
| `reboot_detail` | `wua` and `registry` {pending, reasons} (the pending-reboot keys, as in `os`): what `reboot_required` was made from |
| `last_search`, `last_install` | `Microsoft.Update.AutoUpdate.Results` LastSearchSuccessDate / LastInstallationSuccessDate (UTC ISO; null = never) |

The search goes online and can take minutes, and the inventory is collected inside the heartbeat, so it runs **in the background**
(`UpdateSearchCache`): started when the last one is 6 hours old (30 minutes after a failure, at once after a wu.* tool changed
something), **capped at 10 minutes** (over the cap = "not measured" with the reason; no new search while the old one still runs).
`itcc-agent inventory` waits for it (at most the cap). On Linux the section says Windows Update exists only on Windows.

**Native tools** (built into the agent, `kind: "native"`, `run_as: "system"`, `entry: "native"`). The server registers them
(`tools/<name>/1/tool.json`, not in this folder) with `verify: {kind: output_schema}`; the outputs carry every field those
`output_schema`s require, and `WindowsUpdateTests.Every_wu_tool_ends_verified_against_its_real_tool_json` runs each tool with the
real tool.json (params_schema, output_schema, verify, timeout_s) and expects **Verified**:

| Tool | Tier | params_schema | Output (`ok` plus) | Notes |
|---|---|---|---|---|
| `wu.scan` | R0 | `{}` | `scanned_at`, `count`, and the `updates` section above (`pending` the list) | a fresh online search (joins one already running); a failed search = `wu_search_failed: <code text>` with the output. `idempotent: true`, `timeout_s` ≥ 900 |
| `wu.download` | R1 | `{kb_ids: string[] (1..50, pattern ^(KB\|kb)?[0-9]{4,8}$) \| all: true}`, exactly one | `downloaded` [KB, also those already downloaded], `failed` [{`kb`, `kb_ids`, `update_id`, `result_code` (WUA's OperationResultCode, null when WUA threw), `result`, `hresult`, `error`}], `action`, `selected`, `succeeded`, `failed_count`, `skipped`, `not_pending` [KB...], `updates` [the update fields + `result` (succeeded / succeeded_with_errors / failed / aborted / already_downloaded / unknown / not_started), `hresult` "0x8024...", `error` text] | `idempotent: true`; already downloaded = `already_downloaded`, nothing fetched; progress posts 10..90 % per update; `timeout_s` 3600 |
| `wu.install` | R2 | `{kb_ids \| all, allow_reboot: boolean (default false)}` | `installed` [KB] instead of `downloaded`, otherwise as wu.download, + `reboot_required`, `rebooted: false`, `allow_reboot` | the server sets `consent_text` (R2); downloads what is missing first, accepts the update's EULA, installs one update at a time (quiet, no source prompts); **never restarts**: when `reboot_required` the server plans `sys.reboot` (with `allow_reboot` as its hint); skips updates that ask the user questions (`skipped_needs_user_input`); refused while another install runs (`wu_busy`) or a restart is owed first (`reboot_required_first`); `timeout_s` 7200 |
| `wu.hide` / `wu.unhide` | R1 | `{kb_id: string}` (required) | `kb_id`, `hidden` (the state now), `found: true`, `result` hidden / already_hidden / unhidden / already_visible, `updates` [{update_id, title}] | `idempotent: true`; a KB that is not pending = `not_found` (output `{ok: false, kb_id, found: false}`) |

Errors (`code: detail`): `bad_params`, `wua_unavailable` (no Windows Update Agent: not Windows, or `AgentPartsOptions.NoUpdateAgent`, which the tests use so the "no WUA" path is the same on every OS), `wu_search_failed`, `wu_busy`, `reboot_required_first`,
`wu_failed` (no update succeeded), `wu_some_failed` (some did; the output lists each), `wu_nothing_installed` (all needed a user),
`not_found`, `timeout`. A failed wu.download / wu.install still carries its output (per-update results). WUA codes are shown as
`0x80240022 WU_E_ALL_UPDATES_FAILED: the operation failed for every update`, `0x8024402C WU_E_PT_WINHTTP_NAME_NOT_RESOLVED: ...`,
`0x80070005 E_ACCESSDENIED: ...` and about a dozen more (`UpdateModels.cs`); unknown codes keep Windows' own message. Native tools
can now post progress (`NativeTools.RunAsync(..., progress)`, one try each, like download milestones). Verify for the server's
tool.json: `{"kind": "output_schema"}` (the per-update results are the evidence; after wu.install the next `wu.scan` /
inventory shows the KB gone).

## TPM device key (Phase 2, `src/Itcc.Agent/Keys/TpmKeyStore.cs`)

`itcc-agent enrol ... --key tpm` (or `install.ps1 -Key tpm`, or `key_type: "tpm"` already in `state\agent.json`) makes the device
key **inside the TPM**: `CngKey.Create(ECDsaP256, "GOLDNET-ITCC-device-key", { Provider = "Microsoft Platform Crypto Provider",
KeyUsage = Signing, ExportPolicy = None, KeyCreationOptions = MachineKey })`, signing through `ECDsaCng`. The private half can
never be read out (not even by an administrator); copying the disk does not copy the key. The public half is sent as SPKI PEM
(from the ECC public blob when the provider will not export parameters). Choice (`KeyStores.Choose`, printed as `key_type=... (why)`):

- an enrolled PC keeps its key type (asking for another is refused: uninstall and enrol again);
- `--key tpm` / settings `tpm`: a probe key is made, signs once and is deleted; if that works the TPM is used, otherwise **DPAPI**,
  with the reason (no TPM, TPM off in the firmware, ...) in the log and the output;
- no `--key`: DPAPI (as before). `--insecure-dev-key`: the plain file (developer machines only).

`key_type` (`tpm` / `dpapi` / `software`) goes to the server at enrolment (`enrol.json` already allows `tpm`). At start-up the agent
opens the key before it sends anything (`KeyStores.Check`, never makes one); a key that cannot be opened (TPM cleared or switched
off, key deleted, DPAPI blob from another PC) is logged as critical, written to `state\key_problem.txt`, and the agent waits,
checking every 5 minutes, instead of sending requests the server would refuse. `itcc-agent status` shows `key_type`, `key_ok`,
`key_error` (checked now) and `key_error_at_agent_start`.

## The ITCC helper (task 1.1, `src/Itcc.Helper/`, `src/Itcc.Agent/Sessions/`, `src/Itcc.Shared/Helper/`)

**What it does.** One `itcc-helper.exe` runs in each signed-in user's session, as that user (never elevated: for an
administrator Windows gives the filtered token). It shows the ITCC tray icon; *Fix a problem*, *Install an app* and *My PC* ask
the agent for a one-time staff link and open it in the default browser (only if the link is on the ITCC server the agent talks
to); *About ITCC* shows the versions, device id and signed-in user. It shows consent dialogs and notifications, and runs the
per-user part of a tool when the agent sends one. Commands: `itcc-helper run --session <id> --pipe <name>` (what the agent
starts; the default), `itcc-helper test-dialog [--timeout <s>]` (shows a consent dialog on the test VM; exit 0 Allow, 1 Not now,
2 timed out; nothing runs), `itcc-helper version`.

**What it never does.** It runs nothing it did not receive over its own pipe from the agent, and no script whose sha256 differs
from the one the agent sent (the signed manifest's): a mismatch is refused before anything is written. It accepts no
connection, opens no port and talks to the server only through the browser link the user asked for. It refuses to start
unless its pipe name is the agent's form `itcc-<its own session>-<32 hex>`, and only one runs per session.

**How it is started (`SessionMonitor`).** Every 10 s the agent lists the sessions (WTSEnumerateSessions; the SID from the
session's own token, WTSQueryUserToken). Every *Active* session with a user gets a helper: the agent first creates the pipe, then
starts `"C:\Program Files\ITCC\versions\<v>\itcc-helper.exe" run --session <id> --pipe <name>` with CreateProcessAsUser on the
user's token after LoadUserProfile and CreateEnvironmentBlock, on `winsta0\default`. A helper that ends is started again at most
once a minute (quick failures back off 1, 2, 4, 8 up to 15 minutes); one that does not attach within 60 s is stopped; helpers of
sessions that ended (or now have another user) are stopped; when the agent stops, so do its helpers. A disconnected session
keeps its helper but never gets a new one. Nothing is started before the PC is enrolled, or when the helper file is missing (then
checked again every 10 minutes). The decisions are pure functions (`SessionPlanner`) tested with fake sessions.

**The pipe.** `\\.\pipe\itcc-<session>-<32 random hex>`, one per session, created by the agent with its own ACL: SYSTEM and
Administrators full control, the session user's SID read/write only, first instance only, 64 KB buffers each way. When the helper connects, the agent
checks (GetNamedPipeClientProcessId) that it is the process it started. Frames: a 4-byte little-endian length, then UTF-8 JSON
(one object, at most 1 MB, nesting ≤ 16). A malformed frame, an unknown message or field, a value out of its limits, an answer to
nothing that was asked, or a bad HMAC closes the pipe (the helper is then restarted).

| Direction | Message | Fields | Meaning |
|---|---|---|---|
| agent → helper | `hello` | `nonce` (32 random bytes, base64url), `server_url`, `device_id`, `agent_version` | first message on a new pipe |
| helper → agent | `attached` | `sid`, `username`, `display_name`, `session_id`, `helper_version`, `hmac` | `hmac` = HMAC-SHA256(key = nonce, `attached|<sid>|<session_id>`); SID and session must be what Windows reports for that session |
| agent → helper | `consent` | `id`, `title`, `text`, `timeout_s` (10..600) | show the dialog |
| helper → agent | `consent_result` | `id`, `answer` (`allow` / `deny` / `timeout`), `at`, `hmac` | `hmac` = HMAC-SHA256(nonce, `<id>|<answer>|<at>`) |
| agent → helper | `notify` | `title`, `text` | a notification (balloon) |
| agent → helper | `run_user_step` | `id`, `tool_name`, `tool_version`, `script`, `script_sha256`, `params_json`, `timeout_s` | run the per-user part |
| helper → agent | `step_result` | `id`, `exit_code`, `stdout`, `stderr`, `*_truncated`, `result_json`, `timed_out`, `duration_ms`, `error` | cut to fit one frame |
| helper → agent | `staff_token_request` | `id`, `page` (`help` / `install` / `device`) | the tray menu (at most one every 3 s) |
| agent → helper | `staff_token` | `id`, `url` + `expires_at`, or `error` | the link to open, or words to show |
| both | `ping` / `pong` | `id` | the agent pings every 30 s; 3 unanswered, or a ping that cannot be written within 90 s (a helper that does not read its pipe), = detached; the helper exits after 100 s without a word |

**When Windows ends the session (7 Dec 2026).** Sign-out, restart or shutdown closes the helper. It first answers every running
user step with `step_result` `error` = `session_ended: <who> is signing out of Windows | Windows is restarting or shutting down;
the step was stopped before it finished` (within 2 s, SystemEvents.SessionEnding), and refuses later steps the same way ("did
not start"); the script's own late result is then dropped, never sent twice. The job fails with that reason instead of
`helper_lost: the helper closed the pipe`, which now also says the helper's process ended (sign-out, restart or a stopped
helper). Found on an office PC (job 32): a 30-minute user job "failed after 3 minutes" only because the PC was restarted.

**Consent** (tools whose job carries `consent: {required: true, title, text, timeout_s}`). Asked of the user the job concerns:
its `target_sid` (the reporter; their console session first if they have several), else the user at the console; for a
SYSTEM tool whose target is not signed in, the console user is asked instead (a user step never runs in someone else's session).
The dialog is always on top, shows the title and plain text, *Allow* and *Not now*, and a countdown from `timeout_s`
(default 120 s); Enter, Escape and closing the window all mean *Not now*; only a click on *Allow* says yes. It is asked again at
the moment the job would run, for every job (never cached). Allow → the job runs and its result carries
`consent: {sid, answer: "allow", at}`, and the user gets a "Done." / "This did not work." notification; deny / timeout →
`declined_by_user` (`deny: ...` / `timeout: ...`) with the same evidence, nothing runs. **Nobody signed in**: the tool runs
without asking only when the signed manifest says `needs_user: false`; otherwise `declined_by_user` `no_user: ...`
(`needs_user` missing in an older manifest = true for R2 tools, false otherwise, as the server decides it). A signed-in user whose
helper is not attached within 30 s → `failed` `helper_unavailable` (nothing runs, the server may retry).

**`run_as`.** `system`: as today. `user`: the agent sends the stored script (hashed again first) and the params plus
`itcc_phase: "user"` to the helper, which writes them to `%LOCALAPPDATA%\ITCC\run-<id>-<random>\` and runs
`powershell.exe -NoProfile -NonInteractive -ExecutionPolicy Bypass -File run.ps1 -ParamsFile params.json` as the user, with the
same environment rules as SYSTEM runs plus the user's home/logon variables (`WindowsPowerShellRunner.UserPassedThrough`), TEMP =
the user's own temp, the same timeout and output caps; the folder is deleted afterwards and the answer is judged and verified
exactly like a SYSTEM run. Nobody signed in → `declined_by_user` `no_user`. `both`: the SYSTEM part runs first (its params have
no `itcc_phase`), then, if it succeeded, the user part (`$P.itcc_phase -eq 'user'` tells a script which part it is); the result's
output is `{ok, phases: {system: <output>, user: <output>}}`, stdout/stderr hold both parts under headers, and the user part
decides the outcome (`user_phase: ...` when it failed). With nobody signed in, `both` runs the SYSTEM part only and says
`user_phase: "skipped: ..."` (unless `needs_user`). Only PowerShell tools run as the user.

**Events** (best effort, `POST /agent/v1/events {events: [{kind, at, data}]}`, batches of 50, queue of 500): `helper_attached`,
`helper_detached` (`session_id`, `username`, `sid`, `helper_version`, `reason`), `consent_shown` (`job_id`, `attempt`, `tool`,
`sid`, `session_id`, `timeout_s`), `consent_answered` (`job_id`, `attempt`, `tool`, `sid`, `answer`, `at`, `detail` when nobody answered), and
`agent_update` (see *Self-update*). A server without the route (404) drops them with one log line.

**The server contract** (implemented in `server/modules/staff` and `modules/devices`):
- `POST /agent/v1/staff-token` (signed) `{sid, username, display_name, session_id, page}` → `201 {url, expires_at}`. The SID,
  user name and session are what Windows reported for the session, not the helper's claims; only the display name comes from
  the helper (plain text, cut to 200 characters). The link must be on the same origin the agent talks to (`baseUrl` of the
  server = the agent's server address), else it is not passed on. 403 / 404 / 429 are shown to the user in plain words; a 429
  is not retried.
- `POST /agent/v1/events` (signed) as above → 204.
- Jobs: `consent` and `target_sid` on the offer; `consent` evidence on the result; the manifest's `needs_user` per tool.

## ITCC Support (10 Dec 2026, `src/Itcc.Helper/SupportForm.cs`, `src/Itcc.Agent/Sessions/SupportSwitch.cs`)

**What the user sees.** The **ITCC Support** window: a GOLDNET header, a status light (grey off, green on), *What do you need help
with?* (optional, 300 characters), *Keep support on for* 1, 2, 4 (default), 8 or 12 hours, and one big button: **Turn on support**
(green) or **Turn off support** (red). While it is on the window says until when and who switched it on, the tray icon carries a
green dot and its tooltip says until when; a balloon says when it ended (a technician ended it, or the time ran out). Closing the
window only hides it. Links: Report a problem, Install an app, My PC (the same one-time links as the tray menu).

**How it opens.** The tray menu's first item *ITCC Support…* or a double-click on the tray icon; and the shortcuts **ITCC Support** in
the Start menu and on the public desktop, which the MSI makes to `C:\Program Files\ITCC\ITCC Support.exe` (the same helper file,
outside `versions\` so the shortcuts survive self-updates). With no arguments that exe runs `open`: it sets the session's event
`Local\ITCC-Support-Open`, which the running helper waits on, and exits; without a running helper it says so in a message box. It
runs and connects to nothing else. Its icon (`src/Itcc.Helper/Assets/itcc-support.ico`) is the exe's ApplicationIcon.

**The Start menu entry on every PC (10 Dec 2026, `Runtime/StartMenuEntry.cs`).** A PC that got the window through a self-update
has no MSI, so at every start the agent (SYSTEM, installed layout only) keeps `C:\Program Files\ITCC\ITCC Support.exe` (a copy
of the running version's helper; copied when missing or older, never downgraded) and the all-users shortcut
`%ProgramData%\Microsoft\Windows\Start Menu\Programs\ITCC Support.lnk` (Windows 10 and 11: All apps, and search "ITCC"),
written through the shell's ShellLink object with `System.AppUserModel.ID` = `GOLDNET.ITCC.Support`. The helper sets the same
ID on its process, so a pinned ITCC Support taskbar icon and the window are one button (the MSI's shortcuts carry it too).
It is written again when missing or when `StartMenuEntry.Rule` changes (`state\start_menu.txt`); failures are logged and tried at
the next start. Windows lets no program pin to the taskbar or Start: the user right-clicks the entry, *Pin to taskbar* / *Pin
to Start*. `uninstall.ps1` deletes the shortcut.

**The pipe.** Two more messages (`HelperMessages`):

| Direction | Message | Fields | Meaning |
|---|---|---|---|
| helper → agent | `support_request` | `id`, `action` (`on` / `off` / `status`), `minutes` (15..720, only with on), `note` (≤ 300, only with on) | the window's button, or "how is it?" |
| agent → helper | `support_state` | `id` (the request's; none when pushed), `on`, `required`, `since`, `until`, `by`, `note`, `error` | the server's answer, or a change the agent learned |

The agent asks `POST /agent/v1/support {action, sid, username, display_name, session_id, minutes, note}` with the SID, user and
session Windows reported (only the display name and the note come from the helper) and answers with the server's state; a switch
less than 3 s after the last is refused on the agent. Every heartbeat answer carries `support` too: when it differs from the last
state the agent pushes `support_state` (no id) to every attached helper. Errors are plain words for the window (server unreachable,
not approved, 404 = an older server, 429 = too often). The server alone decides what the switch allows (setting `support_switch`).

**Live tiles and the ITCC app (10 Dec 2026).** Under the status card four tiles show processor %, memory %, free space on the
Windows drive and time since the last restart (`LiveStats.cs`: GetSystemTimes, GlobalMemoryStatusEx, DriveInfo, the tick count;
every 2 s while the window is visible, nothing sent anywhere; red when memory is over 90 %, the disk under 5 GB or 10 %, or the PC
has run 14 days). **Chat with IT & check my PC** (also in the tray menu) asks for a staff link to the page `app` (`StaffPages.All`;
an older server answers 400) and opens it in Microsoft Edge's app mode (`msedge.exe --app=<url>` from Program Files, so no
address bar), or the default browser without Edge. The window is 440 x 724 at 96 DPI.

**Not yet on real Windows:** the window is WinForms and is only compiled on Linux; the first look is on the test VM after an agent
build. Remote screen view is not part of this (the screen-control work waits for the owner).

## Mikroserv IT Support setup, smaller builds (10 Dec 2026)
- `src/Itcc.Setup/` builds `mikroserv-setup.exe` (.NET Framework 4.8 WinForms, about 90 KB; README *Mikroserv IT Support*). `SetupEngine` is
  install.ps1 in C#; `Latest.cs` (the release reader) is also compiled into the tests. `/screenshots=<dir>` draws each page to a PNG.
- `itcc-agent enrol --request [--cloud] [--pc-name --person --company --contact --note]`: enrolment without a code; `CloudRequested` in
  agent.json. Helper pipe `cloud_request {status|join}` / `cloud_state {device_status, cloud}` (agent 0.6.0+; the helper never sends it to an
  older agent, which would drop the pipe). `Sessions/CloudJoin.cs` answers it.
- Builds are trimmed (`PublishTrimmed`, `TrimMode=partial`: only framework code nothing reaches is dropped; JSON, COM `dynamic`, WMI, options
  binding and WinForms assemblies are rooted in each csproj; built-in COM interop on). Check a trimmed build on the canary PC before release:
  inventory, Windows Update search, the Start menu entry and a job.
  **Never use `System.Runtime.InteropServices.ComTypes` in shipped code** (11 Dec 2026): CoreLib is trimmed, so its COM interfaces keep
  their names but lose the methods nothing calls, and the vtable shifts. Agent 0.6.0 called `IPersistFile.Save` and got `GetClassID`,
  which crashed it at every start; the host rolled it back after 5 minutes on the canary, as designed. Declare every COM interface, in full,
  in our own (untrimmed) assembly; a test in `StartMenuEntryTests` fails on any ComTypes use. 0.6.1 then crashed in the `dynamic` COM
  binder (Microsoft.CSharp calls CoreLib's `ComTypes.ITypeInfo`, cut to 12 of 19 methods: an access violation). So `src/ComInterop.trim.xml`
  keeps CoreLib's ComTypes and CustomMarshalers namespaces whole in all three exes (+10 KB), and build.sh / build.ps1 run
  `build/TrimComCheck` after each publish: it compares every `[ComImport]` interface in `obj/.../linked` with the runtime pack and fails
  the build when one keeps only some of its methods. 0.6.2 is the fixed release; 0.6.3 adds setup fixes seen on the test PC (an emoji
  Windows 10 lacks, no buttons while installing; `/screenshots=` shows the wizard off-screen first, or the pages come out blank).
- `Runtime/PwshProvisioner.cs`: when `<ProgramDir>\pwsh` or the WinGet module is missing, the agent downloads the pins of
  `installer/modules/VERSIONS.json` (also in `RuntimePins`, a test keeps them equal), refuses a wrong sha256, unpacks and swaps; hourly
  retries. `Runtime/VersionFolders.cs`: ten minutes after start, once current.json has `trial: false` and no update is pending, every
  version folder except the current, previous and running one is deleted.
- The Start menu entry is now **Mikroserv IT Support** (the old *ITCC Support* entry is removed; the stable copy `ITCC Support.exe` keeps
  its name).

## Not built yet

- **Helper, not yet seen on real Windows**: the WinForms helper, the session monitor's Win32 calls and the pipe ACL compile and
  are unit-tested on Linux with fakes; CI proves the helper starts (`version`). The first run with a real user session (tray menu,
  consent dialog, a `run_as: user` tool) is the test VM's (planning 15). Not built: HKCU verification rules as the user (they still
  answer "not evaluable" as SYSTEM), toasts beyond the classic balloon, a per-user `run-tool`.
- **An agent update must ship `itcc-helper.exe` too**: the agent starts only the helper in its own `versions\<v>\` folder (an
  update whose manifest entry lacks it is done, with a warning in the log).
- **MSI, not yet run outside CI**: the WiX authoring compiles cleanly as far as WiX goes on Linux (WiX itself is Windows-only), and
  the CI job builds, installs, upgrades and uninstalls it on `windows-latest`; until that job has passed the MSI is untested. Not
  on the test VM yet. A self-update does not replace the service's own `itcc-host.exe` (only the MSI does).
- **Self-update end to end**: unit-tested here, and run for real by CI's `e2e-windows` job (`e2e/README.md`, check E2E-8): a broken
  build is rolled back by ITCC Host after its 5-minute window, a good build is committed and released through the real server. Not yet on
  the test VM.
- **Code signing**: the hook is ready (`installer/sign.ps1`, see *Build and test*) but no OV certificate exists yet (planning 9.5), so CI
  builds stay unsigned and SmartScreen warns until the two secrets are added.
- `appx_present` detection rules and `preconditions` (`service_exists`, `elevated`): not evaluated by the agent yet.
- **Windows Update, not yet run on a real office PC**: the COM calls (`WindowsUpdateAgent.cs`) compile everywhere and the logic is
  tested with `FakeUpdateAgent`; CI's `inventory` step does one real search on `windows-latest` (informational). wu.download /
  wu.install / wu.hide have not touched real WUA yet (the test VM's first job); `last_deployment_change_time` is read from
  `IUpdate.LastDeploymentChangeTime` but has not been seen from a real WUA yet. The search lists visible updates only
  (`IsHidden=0`), so `is_hidden` is always false in `pending` (the README table says wu.scan lists hidden ones too, marked: not done;
  a hidden KB is found by wu.unhide's own `IsHidden=1` search). Not built: driver updates (`Type='Driver'`), WSUS / Microsoft Update service selection, stopping a
  running install (WUA's async Begin/End calls with RequestAbort), per-update download progress inside one update.
- Not measured either: Windows activation, Wi-Fi network name, Store apps, local Administrators membership, `winget_ready`.
- **TPM key, not yet on a real PC**: GitHub's runners usually have no TPM, so CI's `key-selftest --key tpm` most likely reports
  "TPM provider unavailable"; the first real TPM key is the test VM's (with a vTPM) or a laptop's. Not built: TPM key attestation
  (the server takes `key_type: tpm` on trust), moving an enrolled PC from DPAPI to the TPM without enrolling again, an MSI
  property for the key type (`install.ps1 -Key tpm` has it).
- `HKLM\SOFTWARE\ITCC` registry settings from the plan: v0 keeps them in `state\agent.json`.
- Events `agent_error` and `journal_recovered` (they exist on the server, not sent yet).
