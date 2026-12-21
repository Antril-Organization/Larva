#!/bin/sh
# What a release carries besides the installers: the editor extensions and Nest's packages, built for the release's
# version (installers.yml runs it; it can be run by hand the same way).
#
#   sh tools/release-extras.sh <version> <folder>
#
# Writes into <folder>:
#   larva-<x.y.z>.vsix and antril-<x.y.z>.vsix   the VS Code extensions (Larva's and ../Antril's vscode-antril)
#   Nest-<x.y.z>.hive and Nest.Tool-<x.y.z>.hive  the library and the `larva nest` tool (../Nest), as Hive packages
# <x.y.z> is the version without its pre-release (0.9.0 for 0.9.0-beta.2): neither VS Code's extensions nor Hive's
# packages take one yet, and antril.org reads the extensions' files by that name.
#
# Needs larva (LARVA, else the one on PATH) with Antril's language pack (LARVA_LANGUAGES, as for any build), node with
# npm, and Larva, Antril and Nest side by side. With LARVA_SIGNING_KEY (a PEM file) the packages are signed with it;
# with HIVE_PUBLISH (a registry, as antril.org/hive) they are also published there, with its token (HIVE_TOKEN_<HOST>).
set -eu

if [ $# -ne 2 ]; then
    echo "usage: sh tools/release-extras.sh <version> <folder>" >&2
    exit 2
fi
version=$1
root=$(cd "$(dirname "$0")/.." && pwd)
antril=$root/../Antril
nest=$root/../Nest
larva=${LARVA:-larva}
plain=${version%%+*}
plain=${plain%%-*}
case $plain in
    *[!0-9.]* | "" | .* | *. | *..*) echo "not a version: $version" >&2; exit 2 ;;
esac
mkdir -p "$2"
out=$(cd "$2" && pwd)
for folder in "$antril/vscode-antril" "$nest"; do
    [ -d "$folder" ] || { echo "$folder is missing (Larva, Antril and Nest go side by side)" >&2; exit 1; }
done

# The extensions. Their own dependencies are installed when they are not (larva's language client goes in its .vsix).
extension() {
    (
        cd "$1"
        [ -d node_modules ] || npm ci --no-audit --no-fund
        npx --yes @vscode/vsce@3 package "$plain" --no-git-tag-version --no-update-package-json \
            --allow-missing-repository --skip-license -o "$out/$2-$plain.vsix"
    )
}
extension "$root/vscode-larva" larva
extension "$antril/vscode-antril" antril

# Nest's packages, packed from a copy (its project files get the version, and the key when there is one).
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/Nest"
(cd "$nest" && tar cf - --exclude=.git --exclude=bin --exclude=obj .) | (cd "$work/Nest" && tar xf -)
for project in "$work/Nest/project.queen" "$work/Nest/tool/project.queen"; do
    sed -i.bak "s/^\( *version:\) *v[^,]*,/\1 v$plain,/" "$project"
    if [ -n "${LARVA_SIGNING_KEY:-}" ]; then
        sed -i.bak "s|^\( *license:.*[^,]\)\$|\1,\n   sign: \"$LARVA_SIGNING_KEY\"|" "$project"
    fi
    rm -f "$project.bak"
    grep -q "version: v$plain," "$project" || { echo "$project: no version line to set" >&2; exit 1; }
    if [ -n "${HIVE_PUBLISH:-}" ]; then
        "$larva" hive publish "$project" --provider "$HIVE_PUBLISH"
    else
        "$larva" hive pack "$project"
    fi
done
cp "$work"/Nest/bin/*.hive "$work"/Nest/tool/bin/*.hive "$out/"
ls -l "$out"
