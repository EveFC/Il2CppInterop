#!/usr/bin/env bash
set -euo pipefail

# Shared by Il2CppInterop and BepInEx.Android through its pinned submodule.
title=$1
notes=$2
shift 2
tag=${GITHUB_REF_NAME:?}
api="${GITHUB_SERVER_URL%/}/api/v1/repos/${GITHUB_REPOSITORY:?}"
auth="Authorization: token ${GITEA_TOKEN:?}"

[[ $GITHUB_EVENT_NAME == push && $GITHUB_REF == "refs/tags/$tag" ]]
[[ $tag =~ ^v[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?$ ]]
for file in "$@"; do
    test -s "$file" || { echo "Missing or empty asset: $file" >&2; exit 1; }
done
sha256sum --check SHA256SUMS.txt

# Gitea can create a missing tag when creating a release. Only publish the
# original push, including when the ref points to an annotated tag object.
check_tag() {
    curl -fsS --retry 3 -H "$auth" "$api/tags/$tag" |
        jq -e --arg sha "${GITHUB_SHA:?}" '.commit.sha == $sha or .id == $sha' >/dev/null
}

check_tag
body=$(jq -n --arg tag "$tag" --arg sha "$GITHUB_SHA" --arg title "$title" --arg notes "$notes" \
    '{tag_name: $tag, target_commitish: $sha, name: $title, body: $notes, draft: true, prerelease: true}')

# Creating a draft fails on conflicts, so a rerun never overwrites a release.
id=$(curl -fsS -H "$auth" -H 'Content-Type: application/json' -d "$body" "$api/releases" |
    jq -er 'select(.draft and .prerelease) | .id')
echo "Created draft $id for $tag"

for file in "$@"; do
    echo "Uploading $file to $tag"
    curl -fsS -H "$auth" -F "attachment=@$file" "$api/releases/$id/assets" |
        jq -e --arg name "$file" --argjson size "$(stat -c %s "$file")" \
            '.name == $name and .size == $size' >/dev/null
done

check_tag
curl -fsS -X PATCH -H "$auth" -H 'Content-Type: application/json' \
    -d '{"draft":false,"prerelease":true}' "$api/releases/$id" |
    jq -er --arg tag "$tag" 'select(.tag_name == $tag and .prerelease and .draft == false) | .html_url'
