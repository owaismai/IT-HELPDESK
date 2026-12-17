#!/usr/bin/env bash
# Builds the Windows agent (itcc-agent.exe), host (itcc-host.exe) and per-user helper (itcc-helper.exe) as self-contained
# single files into dist/<version>/ with the installer scripts and SHA256SUMS. Trimmed (10 Dec 2026, about 50 MB for the three
# instead of 126): TrimMode partial drops only framework code nothing reaches; the reflection users are rooted in each csproj. Works on Linux with the .NET 10 SDK; installs nothing.
set -euo pipefail
cd "$(dirname "$0")"
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1
VERSION=$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' Directory.Build.props | head -1)
[ -n "$VERSION" ] || { echo "no <Version> in Directory.Build.props" >&2; exit 1; }
OUT="dist/$VERSION"
rm -rf "$OUT"
mkdir -p "$OUT"
for project in Itcc.Agent Itcc.Host Itcc.Helper; do
  dotnet publish "src/$project/$project.csproj" -c Release -r win-x64 --self-contained \
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:PublishReadyToRun=false -p:EnableCompressionInSingleFile=true \
    -p:PublishTrimmed=true -p:TrimMode=partial -p:_SuppressWinFormsTrimError=true -p:BuiltInComInteropSupport=true \
    -p:JsonSerializerIsReflectionEnabledByDefault=true -p:SuppressTrimAnalysisWarnings=true \
    -p:DebugType=none -o "$OUT/.publish-$project" --nologo
  cp "$OUT/.publish-$project/"*.exe "$OUT/"
  rm -rf "$OUT/.publish-$project"
  # No framework COM interface may be cut short by the trimmer (11 Dec 2026: agents 0.6.0 and 0.6.1 crashed that way).
  dotnet run --project build/TrimComCheck -c Release -- "$(ls -d src/$project/obj/Release/net10.0*/win-x64/linked | head -1)"
done
# The Mikroserv IT Support setup (10 Dec 2026): .NET Framework 4.8, about 100 KB; it downloads the three programs above from the server
# it names (ITCC_SETUP_SERVER, default the live server) once this build is released.
dotnet build src/Itcc.Setup/Itcc.Setup.csproj -c Release -p:SetupServer="${ITCC_SETUP_SERVER:-https://itcc.vcom.co.za}" -p:DebugType=none \
  -o "$OUT/.publish-setup" --nologo
cp "$OUT/.publish-setup/mikroserv-setup.exe" "$OUT/"
rm -rf "$OUT/.publish-setup"
cp installer/install.ps1 installer/uninstall.ps1 "$OUT/"
# The Microsoft.WinGet.Client module (pinned in installer/modules/VERSIONS.json), when installer/modules/fetch-winget-module.ps1
# has fetched it: install.ps1 installs it from dist/<version>/modules/. CI always fetches it; a local build may go without.
MODULE_VERSION=$(sed -n 's/.*"version": *"\([^"]*\)".*/\1/p' installer/modules/VERSIONS.json | head -1)
if [ -d "installer/modules/Microsoft.WinGet.Client/$MODULE_VERSION" ]; then
  mkdir -p "$OUT/modules/Microsoft.WinGet.Client"
  cp -r "installer/modules/Microsoft.WinGet.Client/$MODULE_VERSION" "$OUT/modules/Microsoft.WinGet.Client/"
  cp installer/modules/VERSIONS.json "$OUT/modules/"
else
  echo "Note: Microsoft.WinGet.Client $MODULE_VERSION not fetched (installer/modules/fetch-winget-module.ps1); dist has no modules/" >&2
fi
# The private PowerShell 7 (pinned in installer/modules/VERSIONS.json, backlog 2.10), when installer/modules/fetch-pwsh.ps1 has
# fetched it: install.ps1 installs dist/<version>/pwsh/ as C:\Program Files\ITCC\pwsh\.
PWSH_VERSION=$(sed -n '/"PowerShell"/,/}/s/.*"version": *"\([^"]*\)".*/\1/p' installer/modules/VERSIONS.json | head -1)
if [ -f "installer/modules/pwsh/$PWSH_VERSION/pwsh.exe" ]; then
  cp -r "installer/modules/pwsh/$PWSH_VERSION" "$OUT/pwsh"
else
  echo "Note: PowerShell $PWSH_VERSION not fetched (installer/modules/fetch-pwsh.ps1); dist has no pwsh/" >&2
fi
(cd "$OUT" && sha256sum itcc-agent.exe itcc-host.exe itcc-helper.exe mikroserv-setup.exe install.ps1 uninstall.ps1 > SHA256SUMS \
  && for d in modules pwsh; do if [ -d "$d" ]; then find "$d" -type f | LC_ALL=C sort | xargs -d '\n' sha256sum >> SHA256SUMS; fi; done)
echo "Built ITCC agent $VERSION in $OUT:"
ls -l "$OUT"
grep -v -e ' modules/' -e ' pwsh/' "$OUT/SHA256SUMS"
if [ -d "$OUT/modules" ]; then echo "(+ $(grep -c ' modules/' "$OUT/SHA256SUMS") module files in SHA256SUMS)"; fi
if [ -d "$OUT/pwsh" ]; then echo "(+ $(grep -c ' pwsh/' "$OUT/SHA256SUMS") PowerShell 7 files in SHA256SUMS)"; fi
