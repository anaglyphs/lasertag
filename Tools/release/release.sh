#!/bin/bash
# Builds the committed HEAD for each platform in platforms/<name>.sh and uploads it to that platform's
# test channel. All platforms share one build number, tagged release/<number>.
# Builds run one at a time in batch Unity inside ../lasertag_build (see Tools/lib/unity-batch.sh); each
# platform uploads as soon as it has built, while the next one builds. A failed platform doesn't stop the
# others. Rerunning on the same commit resumes: same build number, finished builds reused, uploaded
# platforms skipped.
#
# Usage: Tools/release/release.sh [--dry-run] [platform...]     (RELEASE_DEFAULT_PLATFORMS when none given)
#   --dry-run   check credentials and print the build number and notes, without building or uploading
# Runs in the foreground; Ctrl+C cancels, including a Unity build in progress.
#
# One-time setup:
#   metavr auth login
#   security add-generic-password -a "$USER" -s lasertag-android-keystore -w      (keystore password)
#   security add-generic-password -a "$USER" -s lasertag-android-keyalias -w      (only if the alias password differs)
#   Xcode > Settings > Accounts: signed in to APPLE_TEAM_ID's team
#   gh auth login                                                                 (GitHub releases)
set -Eeuo pipefail
report_unexpected_stop='echo "release: stopped unexpectedly at line $LINENO: $BASH_COMMAND" >&2'
trap "$report_unexpected_stop" ERR

release_dir="$(cd "$(dirname "$0")" && pwd)"
project_dir="$(cd "$release_dir/../.." && pwd)"
source "$release_dir/release.config"

fail() { echo "release: $*" >&2; exit 1; }

# --- helpers platform files share ---

require_android_keystore_passwords() {
	RELEASE_KEYSTORE_PASS="$(security find-generic-password -s lasertag-android-keystore -w 2>/dev/null)" \
		|| fail "no keystore password in the Keychain (see setup in Tools/release/release.sh)"
	RELEASE_KEYALIAS_PASS="$(security find-generic-password -s lasertag-android-keyalias -w 2>/dev/null || true)"
	export RELEASE_KEYSTORE_PASS RELEASE_KEYALIAS_PASS

	local keystore
	keystore="$(git -C "$project_dir" show "$commit:$PLATFORM_PROFILE" |
		sed -n 's/^[[:space:]]*AndroidKeystoreName: *//p')" || fail "couldn't read the committed $PLATFORM_PROFILE"
	[ -n "$keystore" ] || fail "set AndroidKeystoreName in $PLATFORM_PROFILE and commit it"
	[ -f "$keystore" ] || fail "keystore not found at '$keystore' (from the committed $PLATFORM_PROFILE)"
	"$unity_app/../PlaybackEngines/AndroidPlayer/OpenJDK/bin/keytool" -list -keystore "$keystore" -storepass:env RELEASE_KEYSTORE_PASS >/dev/null 2>&1 \
		|| fail "the Keychain's lasertag-android-keystore password doesn't open $keystore"
}

android_version_code() {
	local aapt
	aapt="$(ls "$unity_app"/../PlaybackEngines/AndroidPlayer/SDK/build-tools/*/aapt2 | tail -1)"
	"$aapt" dump badging "$1" | sed -n "s/.*versionCode='\([0-9]*\)'.*/\1/p"
}

# --- driver ---

dry_run=false
if [ "${1:-}" = --dry-run ]; then dry_run=true; shift; fi
read -r -a platforms <<< "${*:-$RELEASE_DEFAULT_PLATFORMS}"
for platform in "${platforms[@]}"; do
	[ -f "$release_dir/platforms/$platform.sh" ] || fail "no platform '$platform' (have: $(ls "$release_dir/platforms" | sed 's/\.sh$//' | xargs))"
done

commit="$(git -C "$project_dir" rev-parse HEAD)"
[ -z "$(git -C "$project_dir" status --porcelain)" ] || echo "release: uncommitted changes are NOT in this release"
git -C "$project_dir" cat-file -e "$commit:Assets/Anaglyph/Editor/ProfileBuild.cs" 2>/dev/null \
	|| fail "the build code isn't committed yet (Assets/Anaglyph/Editor/ProfileBuild.cs)"

source "$project_dir/Tools/lib/unity-batch.sh"

# each platform runs in its own subshell, so platform files can't see each other's settings
in_platform() { local platform="$1"; shift; ( source "$release_dir/platforms/$platform.sh"; "$@" ); }

# in_platform_without_stopping <platform> <command...>: in_platform, leaving the exit status in
# platform_step_status instead of stopping the release
in_platform_without_stopping() {
	local platform="$1"; shift
	trap - ERR
	set +e
	( set -e; trap "$report_unexpected_stop" ERR; source "$release_dir/platforms/$platform.sh"; "$@" )
	platform_step_status=$?
	set -e
	trap "$report_unexpected_stop" ERR
}

echo "release: checking credentials for ${platforms[*]}"
# every credential is checked before the first long build
uses_github=false
for platform in "${platforms[@]}"; do
	in_platform "$platform" platform_preflight
	if in_platform "$platform" declare -F github_release_tags >/dev/null; then uses_github=true; fi
done
github_tags=""
if $uses_github; then
	source "$release_dir/lib/github-release.sh"
	github_tags="$(github_release_tags)" || fail "couldn't read GitHub release tags"
fi

release_numbers() { sed -n 's#^release/\([0-9][0-9]*\)$#\1#p' | sort -n; }

# a commit already tagged by a partly uploaded release keeps its number, so a rerun reuses its builds
build_number="$(git -C "$project_dir" tag -l 'release/*' --points-at "$commit" | release_numbers | tail -1)"
if [ -z "$build_number" ]; then
	highest="$({ git -C "$project_dir" tag -l 'release/*'; cut -f1 <<< "$github_tags"; } | release_numbers | tail -1)"
	highest="${highest:-0}"
	# A subset release can be resumed on Quest later under this same tag.
	profile_floor="$(git -C "$project_dir" show "$commit:Assets/Settings/Build Profiles/Meta Quest.asset" |
		sed -n 's/.*AndroidBundleVersionCode: \([0-9]*\).*/\1/p' | sort -n | tail -1)" || fail "couldn't read the committed Quest profile"
	if [ "${profile_floor:-0}" -gt "$highest" ]; then highest="$profile_floor"; fi
	for platform in "${platforms[@]}"; do
		store_highest="$(in_platform "$platform" platform_highest_store_build_number)" || fail "couldn't read $platform's store build numbers"
		if [ "${store_highest:-0}" -gt "$highest" ]; then highest="$store_highest"; fi
	done
	build_number=$(( highest + 1 ))
fi
if $uses_github; then github_tag_commit "$github_tags" >/dev/null; fi

previous_release="$(git -C "$project_dir" tag -l 'release/*' --no-contains "$commit" --sort=-v:refname | head -1)"
notes="$(git -C "$project_dir" log --format='• %s' --no-merges -20 "${previous_release:+$previous_release..}$commit")"

echo "release: $(git -C "$project_dir" log -1 --format='%h %s' "$commit") as build $build_number to ${platforms[*]}"
if $dry_run; then
	printf 'release: notes:\n%s\nrelease: dry run, nothing built\n' "$notes"
	exit 0
fi
claim_build_worktree
mkdir -p "$build_logs_dir"
log_dir="$(mktemp -d "$build_logs_dir/release-$(date +%Y%m%d-%H%M%S)-XXXXXX")"
# tagged before building, so a rerun after any failure keeps this number
git -C "$project_dir" rev-parse -q --verify "refs/tags/release/$build_number" >/dev/null \
	|| git -C "$project_dir" tag "release/$build_number" "$commit"
[ "$(git -C "$project_dir" rev-parse "refs/tags/release/$build_number^{commit}")" = "$commit" ] \
	|| fail "local release/$build_number belongs to a different commit"

artifact_path() { echo "$build_dir/$PLATFORM_OUTPUT"; }
uploaded_stamp() { echo "$build_dir/Builds/Release/$1.uploaded-from"; }
upload_stamp_matches() { [ "$(cat "$(uploaded_stamp "$1")" 2>/dev/null || true)" = "$commit $build_number" ]; }
already_uploaded() {
	if declare -F platform_upload_complete >/dev/null; then platform_upload_complete
	else upload_stamp_matches "$1"
	fi
}

build_platform() {
	local platform="$1" dir artifact log built build_stamp rebuilt=false
	if already_uploaded "$platform"; then
		echo "release: $platform $build_number is already uploaded"
		echo uploaded > "$(upload_result "$platform")"
		return
	fi
	dir="$(prepare_build_worktree "$commit")" || fail "couldn't prepare the build worktree for $commit"
	artifact="$(artifact_path)"
	log="$log_dir/$platform-unity.log"
	build_stamp="$dir/Builds/Release/$platform.built-from"

	if [ -e "$artifact" ] && [ "$(cat "$build_stamp" 2>/dev/null || true)" = "$commit $build_number" ] &&
		built="$(platform_built_number "$artifact" 2>/dev/null)" && [ "$built" = "$build_number" ]; then
		echo "release: reusing the $platform $build_number build of this commit"
	else
		rm -rf "$artifact" "$build_stamp"
		echo "release: building $platform $build_number (log: $log)"
		run_profile_build "$dir" "$PLATFORM_BUILD_TARGET" "$PLATFORM_PROFILE" "$PLATFORM_OUTPUT" "$log" -buildNumber "$build_number" \
			|| fail "$platform build failed; see $log"
		rebuilt=true
		if declare -F platform_save_build_number >/dev/null; then platform_save_build_number "$artifact"; fi
		built="$(platform_built_number "$artifact")"
		[ "$built" = "$build_number" ] || fail "$platform artifact has build number $built, expected $build_number"
	fi

	if declare -F platform_package >/dev/null && { $rebuilt || ! platform_package_ready "$artifact"; }; then
		rm -f "$build_stamp"
		echo "release: packaging $platform $build_number (log: $log_dir/$platform-package.log)"
		platform_package "$artifact" > "$log_dir/$platform-package.log" 2>&1 \
			|| fail "$platform packaging failed; see $log_dir/$platform-package.log"
		platform_package_ready "$artifact" || fail "$platform package missing or invalid"
	fi
	echo "$commit $build_number" > "$build_stamp"
}

upload_platform() {
	local platform="$1" log="$log_dir/$platform-upload.log"
	echo "release: uploading $platform $build_number (log: $log)"
	platform_upload "$(artifact_path)" "$notes" > "$log" 2>&1 || fail "$platform upload failed; see $log"
	echo "$commit $build_number" > "$(uploaded_stamp "$platform")"
	echo "release: $platform $build_number uploaded"
}

# preflight again: it exports the platform's credentials into this platform's subshell
preflight_then_build() { platform_preflight; build_platform "$1"; }

build_result() { echo "$log_dir/$1.build-result"; }
upload_result() { echo "$log_dir/$1.upload-result"; }

# uploads one platform at a time (they share the network), each as soon as its build is done
upload_as_builds_finish() {
	local platform
	for platform in "${platforms[@]}"; do
		until [ -s "$(build_result "$platform")" ]; do
			kill -0 $$ 2>/dev/null || exit 1
			sleep 2
		done
		[ "$(cat "$(build_result "$platform")")" = built ] || continue
		[ ! -s "$(upload_result "$platform")" ] || continue
		in_platform_without_stopping "$platform" upload_platform "$platform"
		if [ "$platform_step_status" -eq 0 ]; then echo uploaded > "$(upload_result "$platform")"; fi
	done
}

# Ctrl+C also stops the background uploads, which ignore it
trap 'trap - INT TERM; echo "release: cancelled" >&2; kill 0' INT TERM
upload_as_builds_finish &
upload_worker=$!
for platform in "${platforms[@]}"; do
	in_platform_without_stopping "$platform" preflight_then_build "$platform"
	if [ "$platform_step_status" -eq 0 ]; then echo built > "$(build_result "$platform")"; else echo failed > "$(build_result "$platform")"; fi
done
wait "$upload_worker" || true

unfinished=""
for platform in "${platforms[@]}"; do
	if [ "$(cat "$(build_result "$platform")")" != built ]; then unfinished="$unfinished $platform(build)"
	elif [ ! -s "$(upload_result "$platform")" ]; then unfinished="$unfinished $platform(upload)"
	fi
done
if [ -n "$unfinished" ]; then
	osascript -e "display notification \"Failed:$unfinished\" with title \"Lasertag release $build_number incomplete\"" 2>/dev/null || true
	fail "build $build_number unfinished:$unfinished. Fix the cause and rerun on this commit to resume (logs: $log_dir)"
fi
osascript -e "display notification \"Build $build_number: ${platforms[*]}\" with title \"Lasertag release done\"" 2>/dev/null || true
