#!/bin/sh
# Run inside the assembled .NET runtime, after all package and executable copies.
set -eu

. /etc/os-release
if [ "$ID" != ubuntu ] || [ "$VERSION_CODENAME" != noble ]; then
    echo "Review the standalone runtime package floors for $PRETTY_NAME." >&2
    exit 1
fi

case "$1" in
    api)
        node_version=$(node -p 'process.release.lts ? process.versions.node : "unsupported"')
        if [ "${node_version%%.*}" != 24 ] ||
           ! dpkg --compare-versions "$node_version" ge 24.24.0; then
            echo "Expected Node 24 LTS >= 24.24.0 for the document converter, found $node_version." >&2
            exit 1
        fi
        ;;
    mcp) ;;
    *) echo "Expected api or mcp." >&2; exit 2 ;;
esac

inventory=$(dpkg-query -W -f='${db:Status-Status}|${source:Package}|${source:Version}\n')
while read -r source minimum; do
    versions=$(printf '%s\n' "$inventory" | awk -F'|' -v source="$source" '$1 == "installed" && $2 == source {print $3}' | sort -u)
    if [ -z "$versions" ]; then
        echo "Expected an installed binary from the $source source package." >&2
        exit 1
    fi
    for version in $versions; do
        if ! dpkg --compare-versions "$version" ge "$minimum"; then
            echo "$source $version is below the reviewed Noble fix $minimum." >&2
            exit 1
        fi
    done
done <<'FLOORS'
glibc 2.39-0ubuntu8.13
util-linux 2.39.3-9ubuntu6.7
libzstd 1.5.5+dfsg2-2ubuntu0.1
tar 1.35+dfsg-3ubuntu0.5
FLOORS
