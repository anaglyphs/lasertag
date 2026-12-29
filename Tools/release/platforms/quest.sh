# Meta Quest: Meta Quest profile APK to the Meta release channel in release.config, and attached to the
# GitHub release as Lasertag-Quest-<number>.apk.
# A platform file sets PLATFORM_PROFILE, PLATFORM_BUILD_TARGET (Unity -buildTarget) and PLATFORM_OUTPUT
# (relative to the project), and defines:
#   platform_preflight                       fail early on missing credentials
#   platform_highest_store_build_number      highest number the store already has (0 when unknown)
#   platform_built_number <artifact>         the number inside the built artifact
#   platform_save_build_number <artifact>   optional: record the number before the worktree is reset
#   platform_package <artifact>             optional: any slow or failure-prone step to finish before uploads
#   platform_package_ready <artifact>       required with platform_package: check the upload input
#   platform_upload <artifact> <notes>
PLATFORM_PROFILE="Assets/Settings/Build Profiles/Meta Quest.asset"
PLATFORM_BUILD_TARGET=Android
PLATFORM_OUTPUT="Builds/Release/Quest/Lasertag.apk"
source "$release_dir/lib/github-release.sh"

platform_preflight() {
	local status
	[ -n "$META_APP_ID" ] || fail "set META_APP_ID in Tools/release/release.config"
	[ -n "$META_CHANNEL" ] || fail "set META_CHANNEL in Tools/release/release.config"
	status="$(metavr auth status 2>&1)" || fail "couldn't check Meta authentication, run 'metavr auth status'"
	if grep -qi "not authenticated" <<< "$status"; then fail "run 'metavr auth login' first"; fi
	require_android_keystore_passwords
	require_github_release_access
}

# Only a matching build on the requested channel proves that publication succeeded.
quest_channel_numbers() {
	metavr --json store dist channels --app-id "$META_APP_ID" | python3 -I -c '
import json, sys
channels = json.load(sys.stdin)
requested = sys.argv[1].casefold()
codes = {}
for channel in channels:
	name = channel["channel_name"].casefold()
	numbers = [int(build["version_code"]) for build in channel["builds"]]
	codes[name] = max(numbers, default=0)
if requested not in codes:
	sys.exit("No Meta release channel named " + sys.argv[1])
print(max(codes.values()), codes[requested])' "$META_CHANNEL"
}

platform_highest_store_build_number() {
	local numbers
	numbers="$(quest_channel_numbers)" || return 1
	echo "${numbers%% *}"
}

platform_built_number() { android_version_code "$1"; }
platform_release_asset() { echo "Lasertag-Quest-$build_number.apk"; }
platform_upload_complete() {
	local numbers
	github_asset_present "$(platform_release_asset)" || return 1
	if upload_stamp_matches quest; then return 0; fi
	numbers="$(quest_channel_numbers)" || fail "couldn't verify the published Quest build"
	[ "${numbers#* }" = "$build_number" ]
}

platform_upload() {
	local github_apk numbers
	github_apk="$(dirname "$1")/$(platform_release_asset)"
	if ! github_asset_present "$(platform_release_asset)"; then
		cp "$1" "$github_apk" || return 1
		attach_to_github_release "$github_apk" "$2" || return 1
	fi
	if upload_stamp_matches quest; then return 0; fi
	numbers="$(quest_channel_numbers)" || return 1
	if [ "${numbers#* }" = "$build_number" ]; then return 0; fi
	metavr store dist upload --app-id "$META_APP_ID" --channel "$META_CHANNEL" --apk "$1" --notes="$2" --publish
}
