#!/usr/bin/env bash
# Deploy Person Connectome on Linux (Steam + Proton).
#
# Deploy-Mod.ps1 ships the manifest, sources, README, thumbnail and connectome
# carrier with SHA-256 verification, but People Playground 1.28 loads a prebuilt
# assembly and the script does not copy one. This wrapper runs Deploy-Mod.ps1 and
# then places bin/<Configuration>/PersonConnectome.dll at
# Mods/PersonConnectome/bin/PersonConnectome.dll, where PPGCompat resolves it via
# the manifest AssemblyName. See docs/one-point-two-eight.md.
#
# The script also preflights the PPGCompat 1.28 patch, because a Steam update
# silently restores the vanilla Assembly-CSharp.dll and mods then stop loading.
# Exit status 3 means "deployed, but the game is not patched".
#
# Usage: scripts/deploy/deploy-linux.sh [--game-install <dir>] [--no-build] [--configuration Release] [--check-compat]

set -euo pipefail

repositoryRoot="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
configuration="Release"
gameInstall="${PPG_GAME_INSTALL:-$HOME/.local/share/Steam/steamapps/common/People Playground}"
pwshArgs=()
checkCompatOnly=false

while [[ $# -gt 0 ]]; do
    case "$1" in
        --game-install)
            [[ $# -ge 2 ]] || { echo "error: --game-install needs a directory" >&2; exit 2; }
            gameInstall="$2"
            shift 2
            ;;
        --configuration)
            [[ $# -ge 2 ]] || { echo "error: --configuration needs a value" >&2; exit 2; }
            configuration="$2"
            shift 2
            ;;
        --no-build)
            pwshArgs+=("-NoBuild")
            shift
            ;;
        --check-compat)
            checkCompatOnly=true
            shift
            ;;
        -h|--help)
            sed -n '2,16p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'
            exit 0
            ;;
        *)
            echo "error: unknown argument: $1" >&2
            exit 2
            ;;
    esac
done

if [[ ! -d "$gameInstall" ]]; then
    echo "error: game install not found: $gameInstall" >&2
    echo "       pass --game-install or set PPG_GAME_INSTALL" >&2
    exit 1
fi

# Preflight the local PPGCompat patch. 1.28 no longer compiles mod sources, so
# nothing loads unless Assembly-CSharp.dll carries the injected loader calls and
# PPGCompat.dll sits next to it. Returns 0 when patched, 3 when not.
checkCompat() {
    local managed="${gameInstall}/People Playground_Data/Managed"
    local gameAssembly="${managed}/Assembly-CSharp.dll"
    local compatAssembly="${managed}/PPGCompat.dll"

    if [[ ! -f "$gameAssembly" ]]; then
        echo "error: ${gameAssembly} not found" >&2
        return 1
    fi

    if ! grep -aq 'PPGCompat' "$gameAssembly"; then
        echo "warning: Assembly-CSharp.dll has no PPGCompat loader hook (vanilla 1.28)." >&2
        echo "         Mods will not load. Run ppg128patcher, see docs/one-point-two-eight.md." >&2
        return 3
    fi

    if [[ ! -f "$compatAssembly" ]]; then
        echo "warning: Assembly-CSharp.dll is patched but PPGCompat.dll is missing from ${managed}." >&2
        echo "         Copy it from ~/projekty/ppg-128-patch/out/PPGCompat.dll." >&2
        return 3
    fi

    echo "PPGCompat preflight: patched (Assembly-CSharp.dll hook + PPGCompat.dll present)."
    return 0
}

compatStatus=0
checkCompat || compatStatus=$?

if [[ "$compatStatus" -eq 1 ]]; then
    exit 1
fi

if [[ "$checkCompatOnly" == true ]]; then
    exit "$compatStatus"
fi

command -v pwsh >/dev/null 2>&1 || { echo "error: pwsh (PowerShell 7) is required" >&2; exit 1; }

# The mod targets net48 with LangVersion 14.0; the distro SDK 6 cannot parse it.
if [[ -x "$HOME/.dotnet/dotnet" ]]; then
    export PATH="$HOME/.dotnet:$PATH"
fi

pwsh -NoProfile -File "$repositoryRoot/scripts/deploy/Deploy-Mod.ps1" \
    -GameInstall "$gameInstall" \
    -Configuration "$configuration" \
    "${pwshArgs[@]}"

assembly="${repositoryRoot}/bin/${configuration}/PersonConnectome.dll"
if [[ ! -f "$assembly" ]]; then
    echo "error: prebuilt assembly not found: $assembly" >&2
    echo "       build it first: dotnet build src/PersonConnectome.Mod.csproj -c $configuration -p:PeoplePlaygroundInstall=\"$gameInstall\"" >&2
    exit 1
fi

targetDirectory="${gameInstall}/Mods/PersonConnectome/bin"
targetAssembly="${targetDirectory}/PersonConnectome.dll"
mkdir -p "$targetDirectory"
cp -f "$assembly" "$targetAssembly"

if ! cmp -s "$assembly" "$targetAssembly"; then
    echo "error: copied assembly does not match $assembly" >&2
    exit 1
fi

echo "Copied $(basename "$assembly") to: $targetAssembly"

if [[ "$compatStatus" -eq 3 ]]; then
    echo "Deployed, but the game is not patched; see docs/one-point-two-eight.md." >&2
    exit 3
fi

echo "Restart the game and check Player.log for: [PPGCompat] loaded assembly 'PersonConnectome'"
