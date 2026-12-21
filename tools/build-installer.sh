#!/bin/sh
# Builds Larva's installer for Linux or macOS into artifacts/installer (what tools/build-installer.ps1 does on Windows):
#   Larva-<version>-linux-x64.tar.gz    larva, its language packs, the compiled System.Core and System.Bindings, the
#   Larva-<version>-osx-arm64.tar.gz    project templates, the icons of larva's files, and install.sh, which installs it
#                                       all for the current user (./install.sh --help lists its options)
#
#   tools/build-installer.sh
set -eu
root=$(cd "$(dirname "$0")/.." && pwd)
version=$(tr -d '[:space:]' < "$root/VERSION")
out="$root/artifacts/installer"

# 1. larva, native, with its language packs.
sh "$root/tools/publish-larva.sh"
case "$(uname -s)" in
    Linux) rid=linux-x64 ;;
    Darwin) rid=osx-arm64 ;;
esac

# 2. What gets installed: larva and LLVM's libraries, the language packs, System.Core and System.Bindings compiled into
#    libraries (no sources ship), the templates of `larva new` as Larva HIR, the icons, a note and the installer.
stage="$out/Larva-$version-$rid"
rm -rf "$stage"
mkdir -p "$stage/icons"
cp "$root/artifacts/larva/larva" "$root/artifacts/larva/larva-launcher" "$stage/"
for file in "$root"/artifacts/larva/*.so* "$root"/artifacts/larva/*.dylib; do
    if [ -f "$file" ]; then cp "$file" "$stage/"; fi
done
cp -R "$root/artifacts/larva/languages" "$stage/languages"
"$stage/larva" lib -o "$stage/System.Core.dll" --borrowcheck enforce "$root"/Library/System.Core/*.ant
"$stage/larva" lib -o "$stage/System.Bindings.dll" "$root"/Library/System.Bindings/*.ant
for library in System.Data System.Hir System.Net.Mail System.Testing System.Text.Highlighting System.Text.Markdown System.Web.Server; do
    "$stage/larva" lib -o "$stage/$library.dll" "$root/Library/$library"/*.ant
done
for template in "$root"/Templates/*/; do
    "$stage/larva" new --pack "${template%/}" -o "$stage/templates"
done
for name in lva lvo lvm bind queen tqueen qbin hive weave; do
    cp "$root/brand/file-$name.svg" "$root/brand/file-$name.icns" "$stage/icons/"
done
cp "$root/brand/larva-app.svg" "$root/brand/larva-app.icns" "$stage/icons/"
cp "$root/tools/installer/install.sh" "$stage/install.sh"
chmod +x "$stage/install.sh" "$stage/larva" "$stage/larva-launcher"
cat > "$stage/README.txt" <<EOF
Larva $version

./install.sh       installs larva for the current user (./install.sh --help lists its options; --uninstall removes it)
larva-launcher     installed as the `larva` command: runs the version installed that a command (larva +<version>), a
                   project (PROJ larva:) or larva versions default asks for, else the newest stable; larva versions
larva              the toolchain: larva new, larva build, larva lsp (the editor's language server), larva bind, larva hive
                   (packages), larva types
System.Core.dll    the standard library programs are built with (compiled)
System.Bindings.dll  what binding profiles are written against (larva bind --profile Profile.<ext> [library] [headers])
System.Data.dll    databases: connections, commands and rows (SQLite, PostgreSQL)
System.Hir.dll     Larva HIR: assemblies read, written, printed and linked (.lva and library DLLs)
System.Web.Server.dll  an HTTP and HTTPS server: routes, forms, cookies, sign in, static files, a proxy
System.Text.Highlighting.dll  code in colors, by the grammars editors use
System.Text.Markdown.dll  Markdown to HTML, the program's own or a visitor's
System.Net.Mail.dll  mail through an SMTP server
System.Testing.dll  tests and what runs them (larva test)
languages/         the languages larva compiles: one folder each, with its frontend and its manifest
                   (language.json: author, version, the SHA-256 of its files, its signature); larva languages lists them
templates/         the project templates of larva new (larva new lists them; larva new <template> <Name> --lang <language>)
icons/             the icons of larva's files (.lva, .lvo, .lvm, .bind, .queen, .tqueen, .qbin, .hive, .weave)

Native executables are linked by the system's C compiler (cc: clang or gcc; on macOS, the Xcode command line tools).
larva bind preprocesses C headers with clang when it is installed.
EOF

archive="$out/Larva-$version-$rid.tar.gz"
rm -f "$archive"
tar -czf "$archive" -C "$out" "Larva-$version-$rid"

# 3. The installer, tried in a home of its own (never the user's): installed next to an older pre-release (so the one
#    built runs by default, stable or beta), larva answering,
#    file types registered, and all of it removed again.
check=$(mktemp -d)
run() { HOME="$check/home" XDG_DATA_HOME="$check/home/.local/share" LARVA_CONFIG="$check/defaults.json" "$@"; }
older="$check/Larva-0.1.0-alpha.1-$rid"
mkdir -p "$older"
printf '#!/bin/sh\necho "larva 0.1.0-alpha.1"\n' > "$older/larva"
cp "$stage/install.sh" "$older/install.sh"
chmod +x "$older/larva"
run sh "$older/install.sh" --prefix "$check/larva" --no-path --no-hive --no-types
run sh "$stage/install.sh" --prefix "$check/larva" --no-path
run "$check/home/.local/bin/larva" --version | grep -q "larva $version" || { echo "build-installer.sh: larva did not run $version, the newest" >&2; exit 1; }
run "$check/home/.local/bin/larva" +0.1.0-alpha.1 --version | grep -q "larva 0.1.0-alpha.1" || { echo "build-installer.sh: larva +0.1.0-alpha.1 did not run 0.1.0-alpha.1" >&2; exit 1; }
run "$check/home/.local/bin/larva" versions
run sh "$check/larva/versions/$version/install.sh" --uninstall --prefix "$check/larva"
[ -x "$check/larva/versions/0.1.0-alpha.1/larva" ] || { echo "build-installer.sh: removing $version took 0.1.0-alpha.1 too" >&2; exit 1; }
run sh "$check/larva/versions/0.1.0-alpha.1/install.sh" --uninstall --prefix "$check/larva"
if [ -e "$check/larva" ] || [ -e "$check/home/.local/bin/larva" ]; then
    echo "build-installer.sh: the uninstaller left larva behind" >&2
    exit 1
fi
rm -rf "$check"
echo "installer: $archive"
