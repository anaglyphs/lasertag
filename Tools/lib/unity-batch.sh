# Sourced by the build scripts in Tools: batch Unity builds in one worktree beside this checkout, so the
# open editor is untouched. Every platform shares that worktree's Library, which keeps each build target's
# imports side by side. Callers set project_dir and define fail().

build_dir="$(dirname "$project_dir")/lasertag_build"
build_logs_dir="$project_dir/Builds/Logs"

unity_version="$(sed -n 's/^m_EditorVersion: //p' "$project_dir/ProjectSettings/ProjectVersion.txt")"
unity_app="/Applications/Unity/Hub/Editor/$unity_version/Unity.app"
[ -x "$unity_app/Contents/MacOS/Unity" ] || fail "Unity $unity_version is not installed at $unity_app"

# Hold the same file description through upload. A second build could replace an APK or archive
# after Unity closes but before the uploader opens it. The OS releases the lock on exit.
claim_build_worktree() {
	exec 9>> "${build_dir}.lock" || fail "couldn't open the build lock"
	python3 -I -c 'import fcntl
try: fcntl.flock(9, fcntl.LOCK_EX | fcntl.LOCK_NB)
except BlockingIOError: raise SystemExit(1)' || fail "another build is using $build_dir"
}

# prepare_build_worktree <commit>
# Checks out <commit> in build_dir, a detached worktree that keeps its Library and Builds between builds.
# Prints the folder.
prepare_build_worktree() {
	local dir="$build_dir" commit="$1" common actual staging
	pgrep -f -- "-projectPath $dir( |$)" >/dev/null && fail "Unity is already open on $dir"
	if [ ! -e "$dir/.git" ]; then
		git -C "$project_dir" worktree prune || return 1
		git -C "$project_dir" worktree add --quiet --detach "$dir" "$commit" || return 1
	else
		common="$(git -C "$project_dir" rev-parse --path-format=absolute --git-common-dir)" || return 1
		actual="$(git -C "$dir" rev-parse --path-format=absolute --git-common-dir)" || return 1
		[ -f "$dir/.git" ] && [ ! -L "$dir" ] && [ "$actual" = "$common" ] && [ ! "$dir" -ef "$project_dir" ] ||
			fail "$dir is not a build worktree of $project_dir"
		[ "$(git -C "$dir" rev-parse --abbrev-ref HEAD)" = HEAD ] || fail "$dir must be detached for builds"
		git -C "$dir" checkout --quiet --detach --force "$commit" || return 1
		git -C "$dir" clean -fdq || return 1
	fi
	actual="$(git -C "$dir" rev-parse HEAD)" || return 1
	[ "$actual" = "$commit" ] || fail "$dir contains $actual, expected $commit"
	if [ ! -e "$dir/Library" ] && [ -d "$project_dir/Library" ]; then
		# Unity can only see a completed clone. A failed staging folder is untracked.
		staging="$(mktemp -d "$dir/.unity-import-XXXXXX")" || return 1
		echo "cloning $project_dir/Library into $dir" >&2
		cp -Rc "$project_dir/Library" "$staging/Library" || return 1
		rm -f "$staging/Library/EditorInstance.json" "$staging/Library/"*-lock || return 1
		# Gradle's intermediates hold absolute paths into the source checkout.
		rm -rf "$staging/Library/Bee/Android/Prj" || return 1
		mv "$staging/Library" "$dir/Library" || return 1
		rmdir "$staging" || return 1
	fi
	rm -f "$dir/Temp/UnityLockfile" || return 1
	echo "$dir"
}

# working_tree_snapshot: a commit of every file here, committed or not (minus ignored ones), leaving
# your index and branches untouched
working_tree_snapshot() (
	local index tree source_index
	index="$(mktemp)" || return 1
	trap 'rm -f "$index"' EXIT
	source_index="$(git -C "$project_dir" rev-parse --path-format=absolute --git-path index)" || return 1
	cp "$source_index" "$index" || return 1
	GIT_INDEX_FILE="$index" git -C "$project_dir" add -A || return 1
	tree="$(GIT_INDEX_FILE="$index" git -C "$project_dir" write-tree)" || return 1
	git -C "$project_dir" commit-tree "$tree" -p HEAD -m "working tree snapshot"
)

# run_profile_build <dir> <unity build target> <profile asset> <output path> <log> [ProfileBuild args...]
run_profile_build() {
	local dir="$1" build_target="$2" profile="$3" output="$4" log="$5"
	shift 5
	local unity_exit attempt
	for attempt in 1 2 3; do
		unity_exit=0
		# -activeBuildProfile compiles with the profile's defines at launch, so switching profiles needs no relaunch
		"$unity_app/Contents/MacOS/Unity" -batchmode -projectPath "$dir" -buildTarget "$build_target" \
			-activeBuildProfile "$profile" -executeMethod Anaglyph.Editor.ProfileBuild.BuildFromCommandLine \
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
