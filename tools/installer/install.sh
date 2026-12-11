#!/bin/sh
# Larva's installer for Linux and macOS, for the current user (no root):
#
#   ./install.sh [--prefix <folder>] [--no-path] [--no-hive] [--no-types]
#   ./install.sh --uninstall [--prefix <folder>] [--version <version>]
#
# Copies larva into <folder>/versions/<version> (<folder>: on Linux ~/.local/share/larva, on macOS ~/Library/Application
# Support/larva), next to the versions already there, and puts a `larva` command in ~/.local/bin (and that folder on the
# PATH of new shells unless --no-path). It runs the newest stable version installed, unless `larva +<version>`, a
# project's `PROJ larva:` or `larva versions default` asks for another; `larva versions` lists them. It also makes
# https://www.antril.org/hive-api larva's default package registry (not with --no-hive), and shows larva's files
# (.lva, .lvo, .lvm, .bind, .queen, .tqueen, .qbin, .hive, .weave and each language's source files) with their icons (not with --no-types).
# A version's copy (<folder>/versions/<version>/install.sh --uninstall) takes that version back; the last one takes
# all of it, and nothing else.
set -eu

here=$(cd "$(dirname "$0")" && pwd)
system=$(uname -s)
data=${XDG_DATA_HOME:-$HOME/.local/share}
case "$system" in
    Darwin) prefix="$HOME/Library/Application Support/larva" ;;
    *) prefix="$data/larva" ;;
esac
bin="$HOME/.local/bin"
mark="# added by Larva install.sh"
registry="https://www.antril.org/hive-api"
uninstall=no path=yes hive=yes types=yes only=

while [ $# -gt 0 ]; do
    case "$1" in
        --prefix) prefix=$2; shift ;;
        --version) only=${2#v}; shift ;;
        --no-path) path=no ;;
        --no-hive) hive=no ;;
        --no-types) types=no ;;
        --uninstall) uninstall=yes ;;
        -h|--help) sed -n '2,15p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "install.sh: unknown option \`$1\` (--help lists them)" >&2; exit 2 ;;
    esac
    shift
done

# The version in what `larva --version` prints (`larva 0.8.0`, `larva 0.9.0-beta.1`): 0.8.0, 0.9.0-beta.1.
version_number() {
    sed -n 's/^[^0-9]*\([0-9][0-9A-Za-z.-]*\).*/\1/p' | head -n 1
}

# The folder of the version whose files are read (icons, language packs): the one being installed.
home=$prefix

# ── File types ─────────────────────────────────────

# A top-level value of a language pack's manifest (language.json), by its key: a string as it is, an array as its
# values separated by spaces (`manifest_value file extensions` gives `.ant .antx`); nothing when the key is not there.
# With python3 where there is one; otherwise from the text joined into one line (larva writes the manifest indented,
# an array over several lines), its "files" object left out first (file names are its keys, and could be a key's name).
manifest_value() {
    if command -v python3 > /dev/null 2>&1; then
        python3 -I -c 'import json, sys
value = json.load(open(sys.argv[1], encoding="utf-8")).get(sys.argv[2], "")
print(" ".join(str(v) for v in value) if isinstance(value, list) else value)' "$1" "$2" 2> /dev/null && return
    fi
    joined=$(tr -d '\n\r' < "$1" | sed 's/"files"[[:space:]]*:[[:space:]]*{[^}]*}//')
    value=$(printf '%s\n' "$joined" | sed -n "s/.*\"$2\"[[:space:]]*:[[:space:]]*\"\([^\"]*\)\".*/\1/p")
    if [ -z "$value" ]; then
        value=$(printf '%s\n' "$joined" | sed -n "s/.*\"$2\"[[:space:]]*:[[:space:]]*\[\([^]]*\)\].*/\1/p" | tr -d '" ' | tr ',' ' ')
    fi
    printf '%s\n' "$value"
}

# Each kind of file larva reads: extension, type name, what it is, icon (without its extension) in <folder>/icons or a
# language pack; one per line, tab-separated. Language packs add their source files (their manifest's extensions).
file_types() {
    printf '%s\t%s\t%s\t%s\n' \
        lva library "Larva library" "$home/icons/file-lva" \
        lvo object "Larva object file" "$home/icons/file-lvo" \
        lvm module "Larva module" "$home/icons/file-lvm" \
        bind binding "Larva binding description" "$home/icons/file-bind" \
        queen project "Queen file" "$home/icons/file-queen" \
        tqueen profile "Queen profile template" "$home/icons/file-tqueen" \
        qbin queen-binary "Binary queen file" "$home/icons/file-qbin" \
        hive package "Hive package" "$home/icons/file-hive" \
        weave weave "Weave page or component" "$home/icons/file-weave"
    for manifest in "$home"/languages/*/language.json; do
        [ -f "$manifest" ] || continue
        pack=$(dirname "$manifest")
        id=$(manifest_value "$manifest" id)
        name=$(manifest_value "$manifest" name)
        icon=$(manifest_value "$manifest" icon)
        icon=${icon:+$pack/${icon%.*}}
        [ -n "$id" ] || id=$(basename "$pack" | tr 'A-Z' 'a-z')
        [ -n "$name" ] || name=$(basename "$pack")
        for extension in $(manifest_value "$manifest" extensions); do
            printf '%s\t%s\t%s\t%s\n' "${extension#.}" "source-$id" "$name source file" "${icon:-$home/icons/file-lva}"
        done
    done
}

tab=$(printf '\t')

# Linux: MIME types (shared-mime-info) with icons from the user's hicolor theme.
linux_types() {
    mkdir -p "$data/mime/packages" "$data/icons/hicolor/scalable/mimetypes"
    {
        echo '<?xml version="1.0" encoding="UTF-8"?>'
        echo '<mime-info xmlns="http://www.freedesktop.org/standards/shared-mime-info">'
        file_types | while IFS="$tab" read -r extension type description icon; do
            echo "  <mime-type type=\"application/x-larva-$type\">"
            echo "    <comment>$description</comment>"
            echo "    <icon name=\"application-x-larva-$type\"/>"
            echo "    <glob pattern=\"*.$extension\"/>"
            echo "  </mime-type>"
            if [ -f "$icon.svg" ]; then cp "$icon.svg" "$data/icons/hicolor/scalable/mimetypes/application-x-larva-$type.svg"; fi
        done
        echo '</mime-info>'
    } > "$data/mime/packages/larva.xml"
    refresh_linux
}

refresh_linux() {
    if command -v update-mime-database > /dev/null 2>&1; then update-mime-database "$data/mime" > /dev/null 2>&1 || true; fi
    if command -v gtk-update-icon-cache > /dev/null 2>&1; then gtk-update-icon-cache -f -t "$data/icons/hicolor" > /dev/null 2>&1 || true; fi
}

remove_linux_types() {
    rm -f "$data/mime/packages/larva.xml" "$data"/icons/hicolor/scalable/mimetypes/application-x-larva-*.svg
    refresh_linux
}

app="$HOME/Applications/Larva Files.app"
lsregister=/System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister

# macOS: an application bundle that declares the types (Uniform Type Identifiers) and their icons, registered with
# Launch Services; it opens nothing (its handler rank is None), it only names and draws larva's files.
mac_types() {
    bundle_version=$("$home/larva" --version 2>/dev/null | version_number)
    mkdir -p "$app/Contents/MacOS" "$app/Contents/Resources"
    cp "$home/icons/larva-app.icns" "$app/Contents/Resources/Larva.icns"
    printf '#!/bin/sh\nexit 0\n' > "$app/Contents/MacOS/larva-files"
    chmod +x "$app/Contents/MacOS/larva-files"
    types="" documents=""
    while IFS="$tab" read -r extension type description icon; do
        if [ -f "$icon.icns" ]; then cp "$icon.icns" "$app/Contents/Resources/$type.icns"; fi
        conforms="public.data"
        case "$type" in source-*|binding|project) conforms="public.plain-text" ;; esac
        types="$types
    <dict>
      <key>UTTypeIdentifier</key><string>org.larva.$type</string>
      <key>UTTypeDescription</key><string>$description</string>
      <key>UTTypeConformsTo</key><array><string>$conforms</string></array>
      <key>UTTypeIconFile</key><string>$type.icns</string>
      <key>UTTypeTagSpecification</key><dict><key>public.filename-extension</key><array><string>$extension</string></array></dict>
    </dict>"
        documents="$documents
    <dict>
      <key>CFBundleTypeName</key><string>$description</string>
      <key>CFBundleTypeRole</key><string>None</string>
      <key>LSHandlerRank</key><string>None</string>
      <key>CFBundleTypeIconFile</key><string>$type.icns</string>
      <key>LSItemContentTypes</key><array><string>org.larva.$type</string></array>
    </dict>"
    done <<EOF
$(file_types)
EOF
    cat > "$app/Contents/Info.plist" <<EOF
<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0">
<dict>
  <key>CFBundleIdentifier</key><string>org.larva.files</string>
  <key>CFBundleName</key><string>Larva Files</string>
  <key>CFBundleExecutable</key><string>larva-files</string>
  <key>CFBundleIconFile</key><string>Larva.icns</string>
  <key>CFBundlePackageType</key><string>APPL</string>
  <key>CFBundleShortVersionString</key><string>${bundle_version:-0.0.0}</string>
  <key>LSUIElement</key><true/>
  <key>UTExportedTypeDeclarations</key>
  <array>$types
  </array>
  <key>CFBundleDocumentTypes</key>
  <array>$documents
  </array>
</dict>
</plist>
EOF
    if [ -x "$lsregister" ]; then "$lsregister" -f "$app" || true; fi
}

remove_mac_types() {
    if [ -d "$app" ]; then
        if [ -x "$lsregister" ]; then "$lsregister" -u "$app" > /dev/null 2>&1 || true; fi
        rm -rf "$app"
    fi
}

# ── The PATH of new shells ─────────────────────────

profile() {
    case "$system" in
        Darwin) echo "$HOME/.zprofile" ;;
        *) echo "$HOME/.profile" ;;
    esac
}

remove_path() {
    file=$(profile)
    if [ -f "$file" ] && grep -q "$mark" "$file"; then
        { grep -v "$mark" "$file" || true; } > "$file.larva"
        mv "$file.larva" "$file"
    fi
}

# ── Uninstall ──────────────────────────────────────

# The versions installed in <folder>/versions, one per line.
installed_versions() {
    for folder in "$prefix"/versions/*/; do
        [ -f "$folder/larva" ] && basename "$folder"
    done
    return 0
}

# One version's files taken back: the ones its install put there (its list); anything else in its folder stays.
remove_version() {
    folder="$prefix/versions/$1"
    if [ -f "$folder/uninstall.files" ]; then
        while IFS= read -r file; do
            [ -n "$file" ] && rm -f "$folder/$file"
        done < "$folder/uninstall.files"
        rm -f "$folder/uninstall.files"
        find "$folder" -depth -type d -empty -exec rmdir {} \; 2> /dev/null || true
    else
        rm -rf "$folder" # `larva versions install` put it there whole
    fi
    if [ -f "$prefix/default" ] && [ "$(cat "$prefix/default")" = "$1" ]; then rm -f "$prefix/default"; fi
}

remove_types() { if [ "$system" = Darwin ]; then remove_mac_types; else remove_linux_types; fi; }

if [ "$uninstall" = yes ]; then
    # The version named; else this copy's own (versions/<version>/install.sh); else all of them.
    if [ -z "$only" ]; then
        case "$here" in "$(cd "$prefix" 2> /dev/null && pwd)"/versions/*) only=$(basename "$here") ;; esac
    fi
    if [ -n "$only" ]; then
        if [ ! -f "$prefix/versions/$only/larva" ]; then
            echo "install.sh: no larva $only in $prefix" >&2
            exit 1
        fi
        remove_version "$only"
        echo "Larva $only was removed."
    else
        if [ -z "$(installed_versions)" ]; then
            echo "install.sh: no larva in $prefix" >&2
            exit 1
        fi
        for version in $(installed_versions); do remove_version "$version"; done
    fi
    if [ -z "$(installed_versions)" ]; then
        # The last version: larva itself goes.
        remove_types
        remove_path
        if [ -f "$bin/larva" ] && grep -q "$mark" "$bin/larva"; then rm -f "$bin/larva"; fi
        rm -f "$prefix/bin/larva" "$prefix/default"
        rmdir "$prefix/bin" "$prefix/versions" "$prefix" 2> /dev/null || true
        echo "Larva was removed."
    fi
    exit 0
fi

# ── Install ────────────────────────────────────────

if [ ! -f "$here/larva" ]; then
    echo "install.sh: run the install.sh that comes with larva (next to it)" >&2
    exit 1
fi
version=$("$here/larva" --version 2>/dev/null | version_number)
if [ -z "$version" ]; then
    echo "install.sh: $here/larva does not say its version (larva --version)" >&2
    exit 1
fi
home="$prefix/versions/$version"
echo "Larva $version into $home"
mkdir -p "$prefix" "$bin"

# An older Larva installed straight into <folder> becomes one of the versions: its files (its list) moved into
# versions/<its version>; one that does not say its version is removed.
if [ -f "$prefix/larva" ] && [ -f "$prefix/uninstall.files" ]; then
    old=$("$prefix/larva" --version 2>/dev/null | version_number || true)
    if [ -n "$old" ] && [ ! -d "$prefix/versions/$old" ]; then
        echo "Larva $old, installed in $prefix, is kept as $prefix/versions/$old"
        while IFS= read -r file; do
            if [ -n "$file" ] && [ "$file" != uninstall.files ] && [ -f "$prefix/$file" ]; then
                mkdir -p "$(dirname "$prefix/versions/$old/$file")"
                mv "$prefix/$file" "$prefix/versions/$old/$file"
            fi
        done < "$prefix/uninstall.files"
        mv "$prefix/uninstall.files" "$prefix/versions/$old/uninstall.files"
        # Its uninstaller knew one installation only: this one knows the versions.
        cp "$here/install.sh" "$prefix/versions/$old/install.sh"
        chmod +x "$prefix/versions/$old/install.sh"
    else
        while IFS= read -r file; do
            [ -n "$file" ] && rm -f "$prefix/$file"
        done < "$prefix/uninstall.files"
        rm -f "$prefix/uninstall.files"
    fi
    for folder in "$prefix"/*/; do
        case "$folder" in "$prefix/versions/"|"$prefix/bin/") ;; *) find "$folder" -depth -type d -empty -exec rmdir {} \; 2> /dev/null || true ;; esac
    done
fi

# Every file of the archive (this script too: in versions/<version> it is that version's uninstaller), and the list.
mkdir -p "$home"
(cd "$here" && find . -type f ! -name uninstall.files | sed 's|^\./||') > "$home/uninstall.files.new"
if [ "$here" != "$(cd "$home" && pwd)" ]; then
    while IFS= read -r file; do
        mkdir -p "$(dirname "$home/$file")"
        cp -p "$here/$file" "$home/$file"
    done < "$home/uninstall.files.new"
fi
mv "$home/uninstall.files.new" "$home/uninstall.files"
chmod +x "$home/larva" "$home/install.sh"
if [ "$system" = Darwin ]; then
    # Downloaded files are quarantined: larva's own (its folder only) are let run.
    xattr -dr com.apple.quarantine "$prefix" 2> /dev/null || true
fi

# The launcher, <folder>/bin/larva: it runs the version asked for (each launcher knows every layout so far: the one just
# installed is used). Replaced by a new file, not written over: one running (an editor's `larva lsp`) keeps its own.
if [ -f "$home/larva-launcher" ]; then
    mkdir -p "$prefix/bin"
    cp -p "$home/larva-launcher" "$prefix/bin/larva.new"
    chmod +x "$prefix/bin/larva.new"
    mv -f "$prefix/bin/larva.new" "$prefix/bin/larva"
    launcher="$prefix/bin/larva"
else
    launcher="$home/larva" # a build without one: this version only
fi

# The `larva` command: a script that runs the launcher (larva finds its libraries next to itself, not next to a link).
if [ -f "$bin/larva" ] && ! grep -q "$mark" "$bin/larva"; then
    echo "install.sh: $bin/larva is not Larva's: left as it is (larva is $launcher)" >&2
else
    printf '#!/bin/sh\n%s launcher (install.sh --uninstall removes it)\nexec "%s" "$@"\n' "$mark" "$launcher" > "$bin/larva"
    chmod +x "$bin/larva"
fi

if [ "$path" = yes ]; then
    case ":$PATH:" in
        *":$bin:"*) ;;
        *)
            file=$(profile)
            if ! { [ -f "$file" ] && grep -q "$mark" "$file"; }; then
                printf 'export PATH="$HOME/.local/bin:$PATH" %s\n' "$mark" >> "$file"
            fi
            echo "$bin is on the PATH of new shells ($file)."
            ;;
    esac
fi

if [ "$hive" = yes ]; then
    current=$("$home/larva" config hive.provider 2>/dev/null || echo "-")
    case "$current" in
        *www.antril.org/hive-api*) ;;
        -|"") "$home/larva" config hive.provider "$registry" > /dev/null ;;
        *) "$home/larva" config hive.provider "$registry,$current" > /dev/null ;;
    esac
fi

if [ "$types" = yes ]; then
    if [ "$system" = Darwin ]; then mac_types; else linux_types; fi
fi

if command -v cc > /dev/null 2>&1; then
    echo "  ok   C compiler (native executables)"
else
    echo "  --   no C compiler (cc): \`larva build\` of native executables needs one (clang or gcc; on macOS: xcode-select --install)"
fi
if command -v clang > /dev/null 2>&1; then
    echo "  ok   clang (C header preprocessing in larva bind)"
else
    echo "  --   clang not found: larva bind reads headers without preprocessing"
fi
if [ "$launcher" = "$home/larva" ]; then answer=$("$launcher" --version 2>/dev/null || true); else answer=$("$launcher" "+$version" --version 2>/dev/null || true); fi
echo "Installed: ${answer:-larva $version}"
if [ -x "$prefix/bin/larva" ] && [ "$(installed_versions | wc -l)" -gt 1 ]; then
    echo "Installed side by side: $(installed_versions | tr '\n' ' ')(larva versions lists them; larva runs the newest stable one unless a project or \`larva +<version>\` asks for another)"
fi
