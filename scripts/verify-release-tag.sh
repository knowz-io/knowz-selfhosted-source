#!/usr/bin/env bash
# Run from a full checkout of the protected publisher main branch.
set -euo pipefail

fail() { echo "$*" >&2; exit 1; }

number='(0|[1-9][0-9]*)'
[[ $GITHUB_REF =~ ^refs/tags/v$number\.$number\.$number$ ]] || fail "Expected a vMAJOR.MINOR.PATCH release tag."
[[ $GITHUB_SHA =~ ^[0-9a-f]{40}$ ]] || fail "Expected a full event SHA."
tag_commit=$(git rev-parse --verify "${GITHUB_REF}^{commit}") || fail "Release tag is missing."
event_commit=$(git rev-parse --verify "${GITHUB_SHA}^{commit}") || fail "Event commit is missing."
[[ $event_commit == "$tag_commit" ]] || fail "Release tag no longer resolves to the event commit."
git merge-base --is-ancestor "$tag_commit" refs/remotes/origin/main || fail "Tagged commit is outside publisher main."

repo_path="repos/$GITHUB_REPOSITORY"
[[ $(gh api "$repo_path/branches/main" --jq '.protected') == true ]] || fail "Publisher main must be protected."
gh api --paginate "$repo_path/commits/$tag_commit/pulls" |
    jq -es --arg repo "$GITHUB_REPOSITORY" --arg commit "$tag_commit" '
        any(.[][]; .merged_at != null and .merge_commit_sha == $commit
            and .base.ref == "main" and .base.repo.full_name == $repo)
    ' >/dev/null || fail "The release tag must match a landed publisher-main pull request."

echo "Admitted ${GITHUB_REF#refs/tags/} on publisher main at $tag_commit."
