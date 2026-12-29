# Desktop operator server shared by platforms/windows.sh and platforms/linux.sh: a Mono player zipped as
# Lasertag-Operator-<OPERATOR_OS>-<number>.zip and attached to the GitHub release on the release/<number> tag.
# The operator app's updater (GitHubReleaseUpdater) finds builds by that tag and zip name.
# Mono, because Unity on macOS can't build Windows or Linux IL2CPP players (Burst still compiles).
# Needs: OPERATOR_OS, OPERATOR_MODULE (Unity PlaybackEngines folder), PLATFORM_* set by the platform file,
# and GitHub release access (lib/github-release.sh).
source "$release_dir/lib/github-release.sh"

operator_zip() { echo "$(dirname "$(dirname "$1")")/Lasertag-Operator-$OPERATOR_OS-$build_number.zip"; }

platform_preflight() {
	[ -d "$unity_app/../PlaybackEngines/$OPERATOR_MODULE" ] \
		|| fail "install Unity Hub's '$OPERATOR_OS Build Support (Mono)' module for Unity $unity_version"
	git -C "$project_dir" cat-file -e "$commit:$PLATFORM_PROFILE" 2>/dev/null || fail "$PLATFORM_PROFILE isn't committed"
	require_github_release_access
}

platform_highest_store_build_number() { echo 0; }

# the next release resets the worktree, so packaging keeps the number BuildProcess stamped into the game
stamped_number_file() { echo "$(dirname "$(dirname "$1")")/$OPERATOR_OS.build-number"; }
platform_built_number() {
	operator_player_ready "$1" || return 1
	cat "$(stamped_number_file "$1")"
}

platform_save_build_number() {
	sed -n 's/^  defaultVal: //p' "$build_dir/Assets/Anaglyph/Resources/BuildNumber.asset" > "$(stamped_number_file "$1")"
}

# Both the raw player and the ZIP need the executable, player library, data, game assembly and Mono.
operator_player_ready() {
	python3 -I - "$@" <<'PY'
import sys, zipfile
from pathlib import Path
player = Path(sys.argv[1])
windows = player.suffix == ".exe"
data = player.stem + "_Data/"
required = [
	player.name, "UnityPlayer.dll" if windows else "UnityPlayer.so",
	data + "globalgamemanagers", data + "Managed/Anaglyph.Lasertag.dll",
	data + "Managed/UnityEngine.CoreModule.dll",
	"MonoBleedingEdge/EmbedRuntime/mono-2.0-bdwgc.dll" if windows else data + "MonoBleedingEdge/x86_64/libmonobdwgc-2.0.so",
]
if len(sys.argv) == 2:
	for name in required:
		path = player.parent / name
		if not path.is_file() or not path.stat().st_size: sys.exit(1)
else:
	try:
		with zipfile.ZipFile(sys.argv[2]) as archive:
			if any(not archive.getinfo(name).file_size for name in required) or archive.testzip(): sys.exit(1)
	except (OSError, KeyError, zipfile.BadZipFile):
		sys.exit(1)
PY
}

platform_package_ready() { operator_player_ready "$1" "$(operator_zip "$1")"; }
platform_upload_complete() { github_asset_present "Lasertag-Operator-$OPERATOR_OS-$build_number.zip"; }

platform_package() {
	local player_dir zip
	player_dir="$(dirname "$1")"
	zip="$(operator_zip "$1")"
	rm -f "$zip" || return 1
	( cd "$player_dir" && zip -qr "$zip" . -x '*_DoNotShip/*' '*_ButDontShipItWithYourGame/*' )
}

platform_upload() { attach_to_github_release "$(operator_zip "$1")" "$2"; }
