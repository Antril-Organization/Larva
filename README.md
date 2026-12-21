<p align="center">
  <img src="brand/larva.svg" alt="Larva" width="120" height="120" />
</p>

<h1 align="center">Larva</h1>

<p align="center">
  <strong>One toolchain for many languages: compiler back ends, build tool, package manager and language server behind a single command.</strong>
</p>

<p align="center">
  <a href="#quick-start">Quick start</a> ·
  <a href="#architecture">Architecture</a> ·
  <a href="#the-larva-command">CLI</a> ·
  <a href="#building-from-source">Building from source</a> ·
  <a href="#repository-layout">Layout</a>
</p>

---

Larva is a language-independent compiler toolchain. A language plugs into Larva as a **language pack**: it turns its source into Larva's high-level IR (HIR). Larva then provides everything else: type checking services, optimization, code generation for native code, WebAssembly and a portable VM, plus memory management, projects, packages, native-library bindings and editor support.

## Highlights

- **Several back ends from one IR.** It compiles to native executables through LLVM or through Larva's own x86-64 code generator. It also targets WebAssembly, either directly or through LLVM, and a portable bytecode VM.
- **Memory management chosen per project.** Tracing GC, reference counting, arenas, manual memory, or a collector you write yourself. Projects with different collectors link into one program, and the boundary between them is checked.
- **Projects without boilerplate.** A small `project.queen` file describes a project's build, dependencies, files and resources. `larva run` rebuilds only what changed.
- **Hive, the package manager.** It handles signed packages, semantic version ranges, a local cache and publishing from the command line.
- **Native bindings.** It reads a DLL's or shared object's exports, or a C header, and generates typed bindings. Structs, unions, callbacks and constants are supported, and binding profiles let you shape the result.
- **Editor support for every language at once.** `larva lsp` is a Language Server Protocol server that serves every installed language pack. It reports diagnostics as you type, offers completion, hover and go-to-definition, and shows decompiled views of library types.
- **A borrow checker.** References can be enforced, reported as warnings, or turned off, for each project.
- **Signed language packs.** Larva checks a pack's signature and files before it loads it.

## Quick start

Installers for Windows, Linux and macOS are published on the [Releases](https://github.com/Antril-Organization/Larva/releases) page. Until the first release is out, [build Larva from source](#building-from-source). Then check it from a new terminal:

```shell
larva --version
larva languages          # the language packs installed, verified
```

Create a project from a template, then build and run it:

```shell
larva new                          # list the templates
larva new Console-App Hello --lang <language>
cd Hello
larva run
```

A web page of Weave components (`.weave`) comes from `larva new Web-App Shop --lang <language>`: `larva run` serves it live from a server at `http://localhost:5000/`, and `larva build --target wasm-llvm --entry Shop.Browser.Start -o wwwroot/app.js` makes it run in the browser from `wwwroot/` (any web server).

Build the same project for other targets:

```shell
larva build                              # native executable, built fast to try it
larva build --release                    # native executable, optimized (LLVM at -O3)
larva build --target wasm-llvm -o app.js # WebAssembly, runs in Node or a browser
larva build --check                      # type-check only, no output
```

## Architecture

```mermaid
flowchart LR
    S["Source code"] --> P["Language pack<br/>(frontend)"]
    P --> H["Larva HIR"]
    H --> I["Larva IR<br/>borrow checker · optimizer"]
    I --> V["IL + VM"]
    I --> L["LLVM"]
    I --> X["x86-64"]
    I --> W["WebAssembly"]
    L --> N["Native executable<br/>or library"]
    X --> N
    H -. "language views" .-> E["Editor services<br/>larva lsp"]
```

| Stage | What it does |
| --- | --- |
| **HIR** | The typed, high-level form every frontend produces: types, members, generics, lambdas, async code, pattern matching. |
| **Larva IR** | The lowered form. The borrow checker, optimizations and the encoding to `.lvo` objects run on it. |
| **Back ends** | The IL and VM (`.lvm` modules), LLVM, Larva's own x86-64 generator, and WebAssembly. |
| **Native runtime** | A small C runtime with the garbage collectors, exceptions, networking and process support. |
| **Language views** | HIR written back as any installed language, for decompiled types, hover and completion. |

## The `larva` command

| Command | What it does |
| --- | --- |
| `larva new [<template> [<Name>]]` | Creates a project from a template. With no template, it lists them. |
| `larva run` | Builds the current project if anything changed, then runs it. |
| `larva test` | Builds and runs the project's tests (`[Test]`, in its sources and in `Name.test.ant`). |
| `larva build` | Builds the current project or the files given: native, `--release` for an optimized program, `--target wasm` or `wasm-llvm`, `--check`, `--dll`, `-O0`…`-O3`. |
| `larva lib -o <Name.dll> <files>` | Compiles a library against the standard library. |
| `larva hive <command>` | Manages packages: `add`, `install`, `restore`, `pack`, `publish`, `verify`, `search`, `info`, `update`, `remove`, `yank`, `list`, `trust`, `key`. |
| `larva bind <lib> <api.bind>` | Generates bindings for a native library. `--list <lib>` shows the library's exports. |
| `larva types` · `show` · `search` | Browse the types of the standard library or any `.dll`, in any installed language or as HIR. |
| `larva languages` | Lists the installed language packs and checks their signatures. |
| `larva config` | Shows or changes this machine's default build settings. |
| `larva lsp` | Starts the language server (stdio) for editors. |
| `larva dap` | Starts the debugger (stdio) for editors: its own on Windows, over `lldb-dap` or `gdb` elsewhere. |

`larva --help` lists every option, including the low-level `link`, `native`, `dis` and module `run` commands.

## Projects

A project is a folder with a `project.queen` file at its top (the project's name is the folder's unless `PROJ` says another). Every key is optional. Keys left out take the machine's defaults (`larva config`), then Larva's own. Larva finds the project from a file or folder up, not above the repository's top.

```queen
queen 1.0;

chunk PROJ:
   name: Viewer,
   type: exe,
   version: v1.2

chunk BUILD:
   gc: refcount,
   backend: llvm,
   optimization: 2

chunk DEPS:
   proj: ../Shared,
   package: Acme/Imaging@^2.1,
   lib: native/zip.dll

chunk FILES:
   copy: assets/**
```

Other chunks cover source selection (`SOURCES`), embedded resources (`RESOURCES`), tools (`TOOLS`) and publishing (`HIVE`).

### Queen profiles

What a queen file may say comes from its **profile**, which the file's name chooses: `project.queen` is read with the `project` profile, a Hive package's `package.queen` with `package` (which extends `project`). A profile is a folder whose `template.tqueen` declares its chunks, the keys each takes, their types and defaults, what is required, and rules between them. Larva checks the file against it (errors and warnings `QN…`), and the editor completes and explains keys and values from it.

```tqueen
tqueen 1.0;
profile project: "A Larva project"

/// How the project is compiled.
chunk BUILD:
   gc: [default, tracing, manual, refcount, arena, custom] = default
   gc.collector: NAME  required when gc == custom  only when gc == custom
   optimization: INT(0..3) = 2

rules:
   error when BUILD.target == wasm and BUILD.backend == x64: "the x64 back end does not make WebAssembly"
```

Types: `TEXT`, `IDENTIFIER`, `NAME`, `INT(a..b)`, `NUMBER`, `BOOL`, `VERSION`, `PATH`/`RPATH`/`APATH`, `FILE(.ext…)`, `FOLDER`, `GLOB`, `URL`, `REGEX("…")`, `[a, b]`, `LIST(T)`, and `A | B`. Modifiers: `= default`, `required`, `many`, `only when …`, `required when …`, `deprecated "…"`, `example "…"`. Larva's own profiles are in [`Profiles/`](Profiles) (built into larva); a folder in `LARVA_PROFILES`, or `profiles/` next to larva, adds profiles or replaces those.

Tools bring profiles too: a tool's project keeps them in `profiles/<name>/template.tqueen`, `larva hive pack` puts them in its package, and a file sees the profiles of its project's tools (`TOOLS`) and of the user's (`larva tool install -g`). So Nest's `nest.queen` is checked and completed wherever Nest is installed. A repository can keep its own in `.larva/profiles/`. Larva's own names (`project`, `package`) cannot be replaced by a tool or a repository.

A profile can be a project of its own: `larva new Queen-Profile Shop` makes `project.queen` (`type: profile`), `profiles/shop/template.tqueen` and `examples/shop.queen`. `larva build` checks the templates and the examples (it compiles nothing), and `larva hive publish` publishes the profiles; a project that adds the package (`larva hive add Author/Shop`) gets its `shop.queen` checked and completed. A project's files also see its own `profiles/`.

`larva queen read <file.queen>` checks a file against its profile and writes it as JSON: every key with its value or its default, and the problems (exit code 1 on errors). Tools read their settings with it. `larva queen new <profile>` writes a new `<profile>.queen` of a profile the folder sees: its chunks with their docs, the keys' defaults written and the other keys as comments with what they take.

A chunk a template declares `many` (`chunk ENDPOINT many:`) may be written any number of times, each checked on its own; `larva queen read` gives a list of objects. A `BYTES` key takes bytes: `b64"…"`, `hex"…"` or `@logo.png` (a file's, relative to the queen file), `BYTES(max 2MB)` no more than that.

`larva queen pack <file.queen>` writes the file in binary (`.qbin`): chunks and keys by their number in the profile, an enumeration's value by its option's number, bytes as they are (no base64), a header with the profile's name and the hash of its layout (a file packed by another version of the profile is QN161). It is a fraction of the text and of its JSON, and is read with no tokenizing. `--self` writes the names too, to read without the profile. `larva queen read` reads `.qbin` files as it reads text, and `larva queen unpack` writes one back as text.

## Platform support

| Platform | Status |
| --- | --- |
| Windows x64 | Supported: the installer (wizard or silent), native builds with the MSVC linker, WebAssembly and the VM. |
| Linux x64 | Supported: `install.sh` installs for your user; native programs are built with LLVM and linked by `cc`, and the tests run on Linux in CI. From Windows, `larva build --target linux-x64` builds Linux programs through WSL. larva's LLVM needs `libz3-4` and `libxml2` (`libxml2.so.2`). |
| macOS arm64 | Supported: `install.sh` installs for your user, macOS programs go through the same builder as Linux, and CI builds and runs programs there. larva's LLVM needs z3 (`brew install z3`). |

### Several versions side by side

Each installer adds its version next to the ones already installed (`versions/<version>`); the `larva` command is a small launcher that runs one of them:
- `larva +0.9.0-beta.1 build` uses that version for one command;
- else a project's `PROJ larva: "0.9.0-beta.1"` (in `project.queen`) uses it inside that project;
- else `larva versions default <version>` uses it for everything (`larva versions default stable` goes back);
- else the newest stable version installed runs (the newest beta when no stable one is).

`larva versions` lists them and says which runs here and why. `larva versions install <version|stable|latest>` downloads one from the releases, and `larva versions remove <version>` removes one. On Windows each version has its own entry in Settings > Apps.

Optional tools:
- **MSVC Build Tools** (C++ workload) link native executables on Windows.
- **clang** preprocesses C headers for `larva bind`.
- **Node.js** runs WebAssembly builds outside a browser.

## Editor support

The **Larva** extension for Visual Studio Code is in [`vscode-larva`](vscode-larva). It runs `larva lsp` for every installed language and understands `.queen` files. It also adds commands to create, run, debug, check and build projects, bind native libraries and show decompiled types. If `larva` is not on your `PATH`, set `larva.path` in VS Code's settings.

## Building from source

**Requirements:** the [.NET 10 SDK](https://dotnet.microsoft.com/download). Native builds also need the optional tools listed under [Platform support](#platform-support).

```shell
dotnet build Larva.slnx
dotnet test --solution Larva.slnx
```

A working copy of Larva loads language packs from the folders listed in `LARVA_LANGUAGES`:

```shell
# Windows
set LARVA_LANGUAGES=C:\path\to\packs
dotnet Larva.Cli\bin\Debug\net10.0\larva.dll languages

# Linux, macOS
export LARVA_LANGUAGES=/path/to/packs
dotnet Larva.Cli/bin/Debug/net10.0/larva.dll languages
```

### Installers

`tools/build-installer.ps1` (Windows) and `tools/build-installer.sh` (Linux, macOS) do the following:
- compile `larva` ahead of time;
- sign the language packs they ship;
- compile the standard library;
- package everything into `LarvaSetup-<version>-win-x64.exe`, a `.zip`, or a `.tar.gz`.

The [`installers`](.github/workflows/installers.yml) workflow builds all three on their own systems and publishes them
as a GitHub release after every push to `prod` whose CI passed: a beta of the version in `VERSION`, and the stable
release of the version before when it goes up. With them go the VS Code extensions, Nest's Hive packages
([`tools/release-extras.sh`](tools/release-extras.sh)) and `SHA256SUMS`, signed with the release key.

## Repository layout

| Folder | Contents |
| --- | --- |
| `Larva.Hir`, `Larva.Hir.Lowering`, `Larva.Hir.Services` | The HIR, its lowering to IR, and the services editors use (catalog, language views). |
| `Larva.IR`, `Larva.IL`, `Larva.Runtime` | Larva IR (types, borrow checker, encoding), the IL it lowers to, and the VM. |
| `Larva.Llvm`, `Larva.X64`, `Larva.Wasm`, `Larva.Driver` | The back ends and the builders of executables and libraries. |
| `Larva.Native` | The native runtime: garbage collectors, exceptions, I/O. |
| `Larva.Build`, `Hive.Core`, `Larva.Bindings` | Project files, the Hive package manager, and native bindings. |
| `Larva.Views` | Weave (`.weave` files): HTML with code in braces, read into a template. What it knows of HTML is in `Data/html.json`, generated by `tools/html-data` from WHATWG HTML, ARIA in HTML, webref, MDN's compatibility data and web-features (`Data/NOTICE`), and kept up to date by the weekly `html-data` workflow, which opens a pull request when it changes. |
| `Larva.Cli` | The `larva` command. |
| `Larva.Launcher` | The `larva` launcher: runs the installed version a command, a project or the default asks for; `larva versions`. |
| `Larva.Setup` | The Windows installer. `tools/installer/install.sh` installs on Linux and macOS. |
| `Library` | The standard library: `System.Core`, and those a build links when a source names them (`System.Bindings`, `System.Data`, `System.Hir`, `System.Net.Mail`, `System.Testing`, `System.Text.Highlighting`, `System.Text.Markdown`, `System.Web.Server`). |
| `Templates` | The templates of `larva new`. |
| `tests` | xUnit v3 test projects. |
| `benchmarks` | The public benchmarks: the same programs in Antril and in other languages, and what times them. |
| `vscode-larva` | The VS Code extension. |
| `brand`, `tools` | Logo, file icons and build scripts. |

## Contributing

Issues and pull requests are welcome. Before you open a pull request:

1. Run `dotnet test --solution Larva.slnx`. Every test must pass.
2. Add tests for new behavior next to the existing ones in `tests/`.
3. Keep each pull request focused on one change, and describe what it changes and why.

Never commit signing keys (`*.pem`, `*.key`). The repository's `.gitignore` already excludes them.
