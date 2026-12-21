# Builds Larva's installer for Windows into artifacts/installer:
#   LarvaSetup-<version>-win-x64.exe   the installer (larva, its language packs, the compiled System.Core and the project
#                                      templates inside; --help lists its options)
#   Larva-<version>-win-x64.zip        the same files to unpack anywhere (no PATH, no Settings > Apps entry)
#
#   tools/build-installer.ps1            the runtime packs from NuGet
#   tools/build-installer.ps1 -Offline   only what the local NuGet cache has
#   -Languages <folders>                 where the native language packs are (default ../Antril/artifacts/languages)
param([switch]$Offline, [string[]]$Languages)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$version = (Get-Content "$root/VERSION" -Raw).Trim()
$out = "$root/artifacts/installer"
$stage = "$out/stage"

# 1. larva, native, with its language packs (native and signed: languages/<name>/).
& "$PSScriptRoot/publish-larva.ps1" -Offline:$Offline -Languages $Languages
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

# 2. What gets installed: larva, its LLVM libraries, the language packs, System.Core and System.Bindings compiled into
#    libraries (System.Core.dll, System.Bindings.dll, by this same larva: no sources ship), the templates of `larva new` as Larva HIR (template.lva:
#    each project's language writes them as its source), a note.
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage | Out-Null
foreach ($file in @("larva.exe", "larva-launcher.exe", "LLVM-C.dll", "libLLVMSharp.dll")) {
    Copy-Item "$root/artifacts/larva/$file" "$stage/$file"
}
Copy-Item -Recurse "$root/artifacts/larva/languages" "$stage/languages"
# The icons Explorer shows larva's files with (the setup registers them: --no-types skips it).
New-Item -ItemType Directory -Force "$stage/icons" | Out-Null
Copy-Item "$root/brand/file-*.ico" "$stage/icons/"
$sources = (Get-ChildItem "$root/Library/System.Core/*.ant").FullName
& "$stage/larva.exe" lib -o "$stage/System.Core.dll" --borrowcheck enforce @sources  # System.Core borrows (`&mut`), whatever this machine defaults to
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$sources = (Get-ChildItem "$root/Library/System.Bindings/*.ant").FullName
& "$stage/larva.exe" lib -o "$stage/System.Bindings.dll" @sources  # what binding profiles derive from (larva bind --profile)
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
$sources = (Get-ChildItem "$root/Library/System.Data/*.ant").FullName
& "$stage/larva.exe" lib -o "$stage/System.Data.dll" @sources  # databases: connections, commands, rows (SQLite, PostgreSQL)
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
foreach ($library in @("System.Hir", "System.Net.Mail", "System.Testing", "System.Text.Highlighting", "System.Text.Markdown", "System.Web.Server")) {  # Larva HIR, what a web site uses, and tests
    $sources = @((Get-ChildItem "$root/Library/$library/*.ant").FullName)  # a list, even of one file
    & "$stage/larva.exe" lib -o "$stage/$library.dll" @sources
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
foreach ($template in Get-ChildItem -Directory "$root/Templates") {
    & "$stage/larva.exe" new --pack $template.FullName -o "$stage/templates"
    if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
}
@"
Larva $version

larva-launcher.exe installed as bin\larva.exe: runs the version installed that a command (larva +<version>), a project
                   (PROJ larva:) or larva versions default asks for, else the newest stable; larva versions lists them
larva.exe          the toolchain: larva new, larva build, larva lsp (the editor's language server), larva bind, larva hive
                   (packages), larva tool (tools installed from Hive, run as larva <command>), larva types
System.Core.dll    the standard library programs are built with (compiled)
System.Bindings.dll  what binding profiles are written against (larva bind --profile Profile.<ext> [library] [headers])
System.Data.dll    databases: connections, commands and rows (SQLite through sqlite3.dll, PostgreSQL)
System.Hir.dll     Larva HIR: assemblies read, written, printed and linked (.lva and library DLLs)
System.Web.Server.dll     an HTTP and HTTPS server: routes, forms, cookies, sign in, static files, a proxy
System.Text.Highlighting.dll  code in colors, by the grammars editors use
System.Text.Markdown.dll  Markdown to HTML, the program's own or a visitor's
System.Net.Mail.dll       mail through an SMTP server
System.Testing.dll        tests and what runs them (larva test)
languages\         the languages larva compiles: one folder each, with its frontend and its manifest
                   (language.json: author, version, the SHA-256 of its files, its signature); larva languages lists them
icons\             the icons of larva's files (.lva, .lvo, .lvm, .bind, .queen, .hive, .weave)
templates\         the project templates of larva new (larva new lists them; larva new <template> <Name> --lang <language>)
LLVM-C.dll, libLLVMSharp.dll   the code generator larva uses

Native executables need the MSVC build tools (Visual Studio Build Tools, C++ workload).
larva bind preprocesses C headers with clang when LLVM is installed.
"@ | Set-Content -Encoding utf8 "$stage/README.txt"

$zip = "$out/Larva-$version-win-x64.zip"
if (Test-Path $zip) { Remove-Item -Force $zip }
Compress-Archive -Path "$stage/*" -DestinationPath $zip

# 3. The installer, with the zip inside.
$env:PATH = "${env:ProgramFiles(x86)}\Microsoft Visual Studio\Installer;" + $env:PATH
$arguments = @("publish", "$root/Larva.Setup/Larva.Setup.csproj", "-c", "Release", "-r", "win-x64", "-p:PublishAot=true",
    "-p:Payload=$zip", "-p:Version=$version", "-o", "$out/setup")
if ($Offline) {
    $arguments += @("-p:RuntimeFrameworkVersion=10.0.12", "--source", "$env:USERPROFILE/.nuget/packages")
}
& dotnet @arguments
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }
Copy-Item "$out/setup/LarvaSetup.exe" "$out/LarvaSetup-$version-win-x64.exe" -Force

# 4. The file types the setup registers, tried on a registry file of its own (--types-test: never the user's registry).
$types = & "$out/setup/LarvaSetup.exe" --types-test $stage | Out-String
Remove-Item "$stage/types.dat*" -Force -ErrorAction SilentlyContinue
$registered, $removed = $types -split "removed:"
foreach ($class in @("Larva.Library", "Larva.Object", "Larva.Project", "Larva.Package")) {
    if ($registered -notmatch [regex]::Escape($class)) { throw "the setup does not register $class`n$types" }
}
if ($removed -match "Larva\.") { throw "the uninstaller leaves file types behind`n$types" }
# A class Windows made for an extension (no icon): larva's icon while installed, none once uninstalled.
if ($registered -notmatch "lvm_auto_file =\s+icon .*file-lvm\.ico") { throw "the setup does not give lvm_auto_file larva's icon`n$types" }
if ($removed -match "lvm_auto_file =\s+icon") { throw "the uninstaller leaves its icon on lvm_auto_file`n$types" }
# 5. The setup, tried in a folder of its own (no PATH, no Settings > Apps entry, no file types, no settings): installed,
#    larva answering through the launcher, and removed again.
$check = Join-Path ([IO.Path]::GetTempPath()) "larva-setup-check-$PID"
$setup = Start-Process "$out/setup/LarvaSetup.exe" -ArgumentList @("--silent", "--dir", "`"$check`"", "--no-path", "--no-registry", "--no-hive", "--no-types") -Wait -PassThru -NoNewWindow
if ($setup.ExitCode -ne 0) { throw "the setup failed ($($setup.ExitCode))" }
$answer = & "$check/bin/larva.exe" --version
if ($answer -ne "larva $version") { throw "the launcher ran `"$answer`", not larva $version" }
& "$check/bin/larva.exe" versions
$removal = Start-Process "$check/uninstall.exe" -ArgumentList @("--uninstall", "--silent", "--dir", "`"$check`"", "--version", $version, "--no-path", "--no-registry") -Wait -PassThru -NoNewWindow
if ($removal.ExitCode -ne 0) { throw "the uninstaller failed ($($removal.ExitCode))" }
Start-Sleep -Seconds 3  # the uninstaller removes itself once it has ended
if (Test-Path "$check/versions") { throw "the uninstaller left $check/versions behind" }
Remove-Item -Recurse -Force $check -ErrorAction SilentlyContinue
Write-Host "installer: $out/LarvaSetup-$version-win-x64.exe"
Write-Host "zip:       $zip"
