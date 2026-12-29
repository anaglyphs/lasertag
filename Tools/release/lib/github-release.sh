# Attaching files to the GitHub release on the release/<number> tag, shared by platform files.
# Needs GITHUB_REPO in release.config and `gh auth login` with push access to it.

require_github_release_access() {
	[ -n "$GITHUB_REPO" ] || fail "set GITHUB_REPO in Tools/release/release.config"
	gh auth status --hostname github.com >/dev/null 2>&1 || fail "run 'gh auth login' first"
	gh repo view "$GITHUB_REPO" --json viewerPermission -q .viewerPermission | grep -qE 'ADMIN|MAINTAIN|WRITE' \
		|| fail "your GitHub account can't publish releases to $GITHUB_REPO"
}

github_release_tags() {
	gh api "repos/$GITHUB_REPO/tags?per_page=100" --paginate \
		-q '.[] | select(.name | startswith("release/")) | [.name, .commit.sha] | @tsv'
}

github_tag_commit() {
	local target
	target="$(awk -v tag="release/$build_number" '$1 == tag { print $2 }' <<< "$1")" || return 1
	[ -z "$target" ] || [ "$target" = "$commit" ] || fail "release/$build_number on GitHub points to $target, expected $commit"
	echo "$target"
}

# GitHub can only tag a commit it has, so push the current branch when the release commit is missing there.
push_commit_if_missing_on_github() {
	git -C "$project_dir" fetch --quiet origin || fail "couldn't reach origin to check for $commit"
	if [ -z "$(git -C "$project_dir" branch -r --contains "$commit")" ]; then
		echo "release: pushing $(git -C "$project_dir" branch --show-current) so GitHub has $commit"
		[ "$(git -C "$project_dir" rev-parse HEAD)" = "$commit" ] || fail "HEAD changed during the build; push $commit first"
		git -C "$project_dir" push origin HEAD || fail "push failed; the release commit must be on GitHub"
	fi
}

# A failed lookup is not evidence that an upload is missing.
github_asset_present() {
	local tag="release/$build_number" tags target state
	tags="$(github_release_tags)" || fail "couldn't read GitHub release tags"
	target="$(github_tag_commit "$tags")" || fail "couldn't verify $tag"
	[ -n "$target" ] || return 1
	state="$(gh api "repos/$GITHUB_REPO/releases?per_page=100" --paginate \
		-q ".[] | select(.tag_name == \"$tag\") | if .draft then \"draft\" else .assets[] | select(.name == \"$1\") | if .size > 0 and .state == \"uploaded\" then \"ready\" else \"incomplete\" end end")" \
		|| fail "couldn't verify GitHub assets for $tag"
	case "$state" in
		ready) return 0 ;;
		""|incomplete) return 1 ;;
		*) fail "cannot resume $tag on GitHub ($state)" ;;
	esac
}

attach_to_github_release() {
	local tag="release/$build_number" tags target draft
	tags="$(github_release_tags)" || fail "couldn't check $tag on GitHub"
	target="$(github_tag_commit "$tags")" || return 1
	if [ -z "$target" ]; then
		push_commit_if_missing_on_github
		# Creating the ref fails if another release claimed the number during the build.
		gh api "repos/$GITHUB_REPO/git/refs" -f ref="refs/tags/$tag" -f sha="$commit" --silent || return 1
	fi
	if draft="$(gh release view "$tag" --repo "$GITHUB_REPO" --json isDraft -q .isDraft 2>/dev/null)"; then
		[ "$draft" = false ] || fail "$tag is a draft on GitHub; resolve the draft before uploading"
		if github_asset_present "$(basename "$1")"; then return 0; fi
		gh release upload "$tag" "$1" --repo "$GITHUB_REPO" --clobber
	else
		gh release create "$tag" "$1" --repo "$GITHUB_REPO" --verify-tag \
			--title "Build $build_number" --notes "$2" --latest
	fi
}
