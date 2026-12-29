# Snapdragon Spaces glasses: the Snapdragon Spaces profile APK, attached to the GitHub release as
# Lasertag-Spaces-<number>.apk (sideloaded; no store channel yet). ProfileBuild hands the profile to SpacesBuild.
PLATFORM_PROFILE="Assets/Settings/Build Profiles/Snapdragon Spaces.asset"
PLATFORM_BUILD_TARGET=Android
PLATFORM_OUTPUT="Builds/Release/Spaces/Lasertag.apk"
source "$release_dir/lib/github-release.sh"

platform_preflight() {
	require_android_keystore_passwords
	require_github_release_access
}

platform_highest_store_build_number() { echo 0; }

platform_built_number() { android_version_code "$1"; }
platform_upload_complete() { github_asset_present "Lasertag-Spaces-$build_number.apk"; }

platform_upload() {
	local github_apk
	github_apk="$(dirname "$1")/Lasertag-Spaces-$build_number.apk"
	cp "$1" "$github_apk" || return 1
	attach_to_github_release "$github_apk" "$2"
}
