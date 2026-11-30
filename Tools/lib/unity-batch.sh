# Sourced by the build scripts in Tools: batch Unity builds in one worktree beside this checkout, so the
# open editor is untouched. Every platform shares that worktree's Library, which keeps each build target's
# imports side by side. Callers set project_dir and define fail().

build_dir="$(dirname "$project_dir")/lasertag_build"
build_logs_dir="$project_dir/Builds/Logs"

unity_version="$(sed -n 's/^m_EditorVersion: //p' "$project_dir/ProjectSettings/ProjectVersion.txt")"
unity_app="/Applications/Unity/Hub/Editor/$unity_version/Unity.app"
[ -x "$unity_app/Contents/MacOS/Unity" ] || fail "Unity $unity_version is not installed at $unity_app"

# prepare_build_worktree <commit>
# Checks out <commit> in build_dir, a detached worktree that keeps its Library and Builds between builds.
# Prints the folder.
prepare_build_worktree() {
	local dir="$build_dir" commit="$1"
	pgrep -f -- "-projectPath $dir( |$)" >/dev/null && fail "Unity is already open on $dir"
	if [ ! -e "$dir/.git" ]; then
		git -C "$project_dir" worktree prune
		git -C "$project_dir" worktree add --quiet --detach "$dir" "$commit"
		echo "cloning $project_dir/Library into $dir" >&2
		cp -Rc "$project_dir/Library" "$dir/Library"
		rm -f "$dir/Library/EditorInstance.json" "$dir/Library/"*-lock
		# Gradle's intermediates hold absolute paths into the source checkout; Unity regenerates them per build
		rm -rf "$dir/Library/Bee/Android/Prj"
	else
		git -C "$dir" checkout --quiet --detach --force "$commit"
		git -C "$dir" clean -fdq
	fi
	rm -f "$dir/Temp/UnityLockfile"
	echo "$dir"
}

# working_tree_snapshot: a commit of every file here, committed or not (minus ignored ones), leaving
# your index and branches untouched
working_tree_snapshot() {
	local index tree
	index="$(mktemp)"
	cp "$(git -C "$project_dir" rev-parse --path-format=absolute --git-path index)" "$index"
	GIT_INDEX_FILE="$index" git -C "$project_dir" add -A
	tree="$(GIT_INDEX_FILE="$index" git -C "$project_dir" write-tree)"
	rm -f "$index"
	git -C "$project_dir" commit-tree "$tree" -p HEAD -m "working tree snapshot"
}

# run_profile_build <dir> <unity build target> <profile asset> <output path> <log> [ProfileBuild args...]
# A profile with its own build code sets build_method for the call (same arguments and exit codes as ProfileBuild).
run_profile_build() {
	local dir="$1" build_target="$2" profile="$3" output="$4" log="$5"
	shift 5
	local unity_exit attempt
	for attempt in 1 2 3; do
		unity_exit=0
		# -activeBuildProfile compiles with the profile's defines at launch, so switching profiles needs no relaunch
		"$unity_app/Contents/MacOS/Unity" -batchmode -projectPath "$dir" -buildTarget "$build_target" \
			-activeBuildProfile "$profile" -executeMethod "${build_method:-Anaglyph.Editor.ProfileBuild.BuildFromCommandLine}" \
			-buildProfilePath "$profile" -buildOutputPath "$output" "$@" -logFile "$log" || unity_exit=$?
		[ "$unity_exit" -eq 0 ] || [ "$attempt" -eq 3 ] && break
		# 2: the build method found the profile inactive at launch and activated it; it needs a relaunch to compile with its defines
		if [ "$unity_exit" -eq 2 ]; then
			echo "switched Unity to $profile, relaunching" >&2
		# Unity's import workers, starting up mid-build on a busy first launch, can delete Addressables'
		# temporary link.xml while the code stripper reads it; the next launch has nothing left to import
		elif grep -q 'link.xml` changed while running `UnityLinker' "$log"; then
			echo "Addressables' link.xml vanished mid-build (Unity import race), building again" >&2
			cp "$log" "$log.attempt$attempt"
		else
			break
		fi
	done
	return "$unity_exit"
}
