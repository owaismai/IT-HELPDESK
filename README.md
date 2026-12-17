# Mikroserv IT Support: the Windows agent

The Windows side of **Mikroserv IT Support** (the ITCC IT Control Centre by GOLDNET): a small service and app that let an IT
team look after office PCs. Licensed under the [MIT licence](LICENSE).

- **ITCC Agent** (`itcc-agent.exe`, a Windows service, run by **ITCC Host** `itcc-host.exe`, which also handles updates and
  rolls back a bad one): reports the PC's health and inventory to the ITCC server it was enrolled with, and runs the jobs that
  server sends. It runs only tools listed in a manifest **signed by that server**, only scripts whose SHA-256 matches it, checks
  each result, and reports it. Jobs that change the PC can ask the signed-in user first.
- **ITCC helper** (`itcc-helper.exe`, in each signed-in user's session): the consent questions, the "ITCC Support" window and
  tray icon, and the parts of a job that must run as the user.
- **Mikroserv IT Support setup** (`mikroserv-setup.exe`) and the MSI (`installer/wix`).

The agent talks only to the ITCC server it is enrolled with. That server (job engine, web screens, the tool scripts, the
AI technician) is a separate, private product and is **not** in this repository: the agent does nothing on its own. Where the
documents here mention `server/`, `planning/` or `tools/` paths other than the ones in this repository, they mean that product.

## Build and test

Needs the .NET 10 SDK.

```bash
cd agent
dotnet test Itcc.sln -c Release
```

The Windows programs are built on Windows (`cd agent; ./build.ps1`) or on Linux (`./build.sh`); see `agent/README.md`
*Build and test*. The `tools/` folder holds only the files the agent's tests check it against (the tool header and a few tool
definitions); the full tool set lives with the server.

Every push runs the tests on Linux and Windows and builds the programs and the MSI (`.github/workflows/build.yml`).

## Code signing policy

Free code signing provided by [SignPath.io](https://about.signpath.io), certificate by [SignPath Foundation](https://signpath.org).

- Only files built by this repository's GitHub Actions workflow from the source in this repository are signed; each release is
  approved by hand before it is signed.
- Committers and reviewers: [the members of this repository](https://github.com/owaismai/IT-HELPDESK/graphs/contributors).
  Approver: the repository owner ([@owaismai](https://github.com/owaismai)).
- All team members use multi-factor authentication for GitHub and SignPath.

## Privacy policy

This program will not transfer any information to other networked systems unless specifically requested by the user or the
person installing or operating it. In detail:

- After an IT administrator enrols the PC with their ITCC server, the agent sends that server only: a heartbeat (uptime, who is
  signed in, battery, pending reboot), the PC's inventory (Windows version, hardware, disks, network, installed programs, key
  services, updates, security state, printers, user profiles), and the results and logs of the jobs that server asked for.
  Nothing is sent to GOLDNET or anyone else unless they operate that server.
- It downloads, when a PC needs them, Microsoft's PowerShell 7 (from github.com) and the Microsoft.WinGet.Client module (from
  powershellgallery.com), each checked against a pinned SHA-256; and Windows updates through Windows Update.
- The setup's "add this computer to Mikroserv" option sends the computer's name and the details typed in to the Mikroserv server
  for approval; without it nothing is sent.

## Security

Please report security problems privately through GitHub's *Report a vulnerability* (Security tab), not in a public issue.
