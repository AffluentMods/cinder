#!/usr/bin/env bash
# The version, which is written in Directory.Build.props and nowhere else.
#
#   packaging/version.sh                 print it
#   packaging/version.sh for-release     print the version a release run must build, or fail
#
# for-release reads GITHUB_REF, GITHUB_EVENT_NAME and INPUT_VERSION from the environment. A tag
# must be "v" plus the version in Directory.Build.props. A run started by hand on a branch
# publishes nothing, so it may name any version.
set -euo pipefail

props="$(dirname "${BASH_SOURCE[0]}")/../Directory.Build.props"
version="$(sed -n 's:.*<Version>\(.*\)</Version>.*:\1:p' "$props")"
semver='^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.]+)?$'

if [[ ! "$version" =~ $semver ]]; then
    echo "No usable <Version> in Directory.Build.props: '$version'" >&2
    exit 1
fi
if [[ "${1:-}" != "for-release" ]]; then
    echo "$version"
    exit 0
fi

if [[ "${GITHUB_REF:-}" == refs/tags/* ]]; then
    if [[ "$GITHUB_REF" != "refs/tags/v$version" ]]; then
        echo "Tag ${GITHUB_REF#refs/tags/} does not match the version in Directory.Build.props, $version." >&2
        exit 1
    fi
    if [[ "${GITHUB_EVENT_NAME:-}" == "workflow_dispatch" && "${INPUT_VERSION:-}" != "$version" ]]; then
        echo "The version entered, '${INPUT_VERSION:-}', is not the tag's, $version." >&2
        exit 1
    fi
elif [[ -n "${INPUT_VERSION:-}" ]]; then
    if [[ ! "$INPUT_VERSION" =~ $semver ]]; then
        echo "Not a version: '$INPUT_VERSION'" >&2
        exit 1
    fi
    version="$INPUT_VERSION"
fi
echo "$version"
