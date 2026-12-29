# iPhone: iOS profile Xcode project, archived and uploaded to TestFlight. See quest.sh for the platform contract.
# Signing uses the Apple account signed in to Xcode (Settings > Accounts) for APPLE_TEAM_ID.
PLATFORM_PROFILE="Assets/Settings/Build Profiles/iOS.asset"
PLATFORM_BUILD_TARGET=iOS
PLATFORM_OUTPUT="Builds/Release/iOS"

platform_preflight() {
	[ -n "$APPLE_TEAM_ID" ] || fail "set APPLE_TEAM_ID in Tools/release/release.config"
}

# reading TestFlight's numbers needs an App Store Connect API key; the release tags cover it
platform_highest_store_build_number() { echo 0; }

platform_built_number() { /usr/libexec/PlistBuddy -c 'Print :CFBundleVersion' "$1/Info.plist"; }

# archiving compiles and signs, so it belongs with the build, before anything uploads
platform_package() { "$project_dir/Tools/ios-testflight.sh" "$APPLE_TEAM_ID" "$1" archive; }

platform_package_ready() {
	local archive="${1}Archive/Lasertag.xcarchive"
	local app="$archive/Products/Applications/Lasertag.app"
	[ -s "$app/Lasertag" ] &&
		[ -s "$app/Info.plist" ] &&
		[ -s "$app/Frameworks/UnityFramework.framework/UnityFramework" ] &&
		[ -s "$app/Data/Managed/Metadata/global-metadata.dat" ] &&
		[ -s "$app/Data/globalgamemanagers" ] &&
		[ "$(/usr/libexec/PlistBuddy -c 'Print :ApplicationProperties:CFBundleVersion' "$archive/Info.plist" 2>/dev/null)" = "$build_number" ]
}

platform_upload() { "$project_dir/Tools/ios-testflight.sh" "$APPLE_TEAM_ID" "$1" upload; }
