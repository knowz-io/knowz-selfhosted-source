#!/usr/bin/env bash
# Exercise real Git tag peeling and ancestry. GitHub metadata is synthetic.
set -euo pipefail
verifier="$(cd "$(dirname "$0")" && pwd)/verify-release-tag.sh"
fixture=$(mktemp -d)
trap 'rm -rf "$fixture"' EXIT
cd "$fixture"
export GIT_CONFIG_GLOBAL=/dev/null GIT_CONFIG_NOSYSTEM=1
git init -qb main
git config user.name Fixture
git config user.email fixture@example.invalid
git commit --allow-empty -qm intermediate
intermediate=$(git rev-parse HEAD)
git tag v0.18.0
git commit --allow-empty -qm reviewed
reviewed=$(git rev-parse HEAD)
git tag v0.20.0
git tag -a v0.20.1 -m annotated
git commit --allow-empty -qm subsequent
git update-ref refs/remotes/origin/main HEAD
git checkout -qb candidate
git commit --allow-empty -qm candidate
git tag v0.20.2
candidate=$(git rev-parse HEAD)

export GITHUB_REPOSITORY=fixture/publisher
export FIXTURE_PROTECTED=true
export FIXTURE_PRS
FIXTURE_PRS=$(jq -cn --arg sha "$reviewed" '[{merged_at: "2026-12-10", merge_commit_sha: $sha, base: {ref: "main", repo: {full_name: "fixture/publisher"}}}]')
gh() {
    case "$*" in
        *"/branches/main --jq .protected") echo "$FIXTURE_PROTECTED" ;;
        *"/pulls") echo "$FIXTURE_PRS" ;;
        *) return 1 ;;
    esac
}
export -f gh

check() {
    local outcome=$1 ref=$2 sha=$3 got=denied
    if GITHUB_REF="$ref" GITHUB_SHA="$sha" bash "$verifier" >case.log 2>&1; then got=admitted; fi
    if [[ $got != "$outcome" ]]; then cat case.log >&2; echo "$ref: expected $outcome, got $got" >&2; exit 1; fi
    echo "$ref: $got"
}

check admitted refs/tags/v0.20.0 "$reviewed"
check admitted refs/tags/v0.20.1 "$reviewed"
check admitted refs/tags/v0.20.1 "$(git rev-parse v0.20.1)"
check denied refs/tags/v0.18.0 "$intermediate"
for ref in refs/heads/v0.20.0 refs/tags/v-not-a-version refs/tags/v0.20 refs/tags/v00.20.0 refs/tags/v0.020.0 refs/tags/v0.20.00 refs/tags/v0.20.0-rc1; do
    git update-ref "$ref" "$reviewed"
    check denied "$ref" "$reviewed"
done
check denied refs/tags/v0.20.99 "$reviewed"
check denied refs/tags/v0.20.0 "$candidate"
check denied refs/tags/v0.20.2 "$candidate"
FIXTURE_PROTECTED=false check denied refs/tags/v0.20.0 "$reviewed"
FIXTURE_PRS='[]' check denied refs/tags/v0.20.0 "$reviewed"
FIXTURE_PRS=$(jq '.[0].merged_at = null' <<<"$FIXTURE_PRS") check denied refs/tags/v0.20.0 "$reviewed"
FIXTURE_PRS=$(jq '.[0].base.ref = "develop"' <<<"$FIXTURE_PRS") check denied refs/tags/v0.20.0 "$reviewed"
FIXTURE_PRS=$(jq '.[0].base.repo.full_name = "fixture/foreign"' <<<"$FIXTURE_PRS") check denied refs/tags/v0.20.0 "$reviewed"
