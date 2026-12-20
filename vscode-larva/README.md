# Larva for Visual Studio Code

The Larva toolchain in VS Code: its language server (`larva lsp`) uses the real compiler for every language installed in Larva, and its commands create, run, check and build projects and bind native libraries.

Each language comes in an extension of its own (its syntax, snippets and icons), which installs this one with it. This extension serves every language such an extension declares, and `.queen` projects.

## Features

- **Errors as you type**: the compiler's own diagnostics for the whole project, a moment after each edit.
- **Completion, hover, go to definition, signature help, outline, workspace symbols and highlights**, from the language server.
- **Queen files** (`project.queen`, `package.queen`, and any profile's file): errors (QN…) as you type, completion of chunk names, of the keys of the chunk you are in and of the values a key takes, and hover on keys, all from the file's profile. Profile templates (`.tqueen`) get their own errors (TQ…) and completion of types and modifiers. A project's dependencies, its `assembly:` libraries (such as bindings) and the GC domains of its `gc:`-different dependencies are what its files are analyzed against.
- **Queen profiles**: the *Queen Profiles* view (in the Explorer) lists the profiles the open file's place sees, and where each comes from (larva, a tool, the repository, an installed folder); clicking one opens its template (larva's own read-only). *Larva: Open the Profile of This File* (the button on a `.queen` file) opens the profile its name chooses; *Larva: New Queen Profile* makes one for the repository (`.larva/profiles/<name>/template.tqueen`). A whole profile project (to publish with Hive) comes from `larva new Queen-Profile <Name>` (or *Larva: New Project from a Template*). Snippets for templates (`profile`, `chunk`, `key list`, `key when`, `rules`…) and queen files (`project`, `chunk`).
- **Weave** (`.weave`: web pages and components): the markup, the directives (`@if`, `@each`, `@code`…), `on:`/`bind:`/`class:`/`style:` attributes and components (a tag with a capital letter) are colored; the code in braces is the file's language's, colored by that language's extension where it has a grammar for it.
- **Icons** for `.queen` and `.tqueen` (a crown), `.bind` and `.weave` (a tag's brackets) files.
- **Commands** (run as tasks in a terminal named Larva):
  - *Larva: New Project from a Template*: `larva new` with one of Larva's templates (`Console-App`, `Library`, `Web-App`…), written in the language you pick, in a folder of its own with its `project.queen`; then opened.
  - *Larva: Run* (Ctrl+F5, or the play button): in a project, `larva run` (built only when something changed, then run); a lone file is built into a temporary folder and run.
  - *Larva: Debug* (F5, or the menu of the play button): builds the project or the file open, without optimizing it, and runs it in the debugger (`larva dap`): breakpoints, steps, the call stack, locals and what they hold, and stops where an exception is thrown. A `launch.json` of type `larva` gives it arguments, a folder, variables or a console window. On Linux and macOS it uses the system's `lldb-dap`, or `gdb` 14 or newer.
  - *Larva: Check*: the errors only (`larva build --check`).
  - *Larva: Build Native Executable*: the project's BUILD `output`, or `NAME.exe` next to a lone file.
  - *Larva: Build WebAssembly*: `NAME.wasm`, `NAME.js` and `NAME.html` (LLVM, optimized).
  - *Larva: Bind a Native Library (C header or .bind)*: `larva bind` on a `.dll`/`.so` with a C header (preprocessed by clang when it is installed) or a `.bind` description: the Larva library `Name.dll` (`Name.Bindings.dll` when `Name.dll` is the native library's own name), its source in the language you pick, and `Name.bind`. *Larva: List a Native Library's Exports* prints what a library exports.
  - *Larva: Generate Bindings from the Profile Open*: `larva bind --profile` on the binding profile open in the editor (a class deriving from `System.Bindings.BindingProfile`).
  - *Larva: Show Type (decompiled)* and *Larva: Restart Language Server*.

A file belongs to the nearest `project.queen` above it (not above the repository's top or the workspace folder): the commands build that project. Otherwise the file is built alone.

## Settings

| Setting | What it does |
| --- | --- |
| `larva.path` | The `larva` command. Empty: `LARVA_HOME`, then where the Larva installer puts it, then `larva` on the PATH. |
| `larva.trace.server` | Logs the LSP messages in the Output panel. |

## Requirements

- **Larva 0.8.0 or newer**, installed on its own (the extension does not bring it): on Windows `LarvaSetup-<version>-win-x64.exe`, on Linux and macOS the `install.sh` of `Larva-<version>-<platform>.tar.gz`. The extension finds it where they put it, through `LARVA_HOME`, on the PATH, or at `larva.path`, and says so when it is missing or too old.
- The language packs of the languages you write (`larva languages` lists them).
- For native executables: the MSVC build tools on Windows, a C compiler elsewhere. For WebAssembly: LLVM's `wasm-ld`, and Node or a browser to run it.

## For language extensions

A language becomes a Larva language in VS Code by declaring it in its extension's `package.json`. Its VS Code language id is the id of its Larva language pack:

```json
"larva": { "languages": ["mylang"] },
"extensionDependencies": ["larva.larva"],
"activationEvents": ["onLanguage:mylang"]
```

The language server then serves its files (and the library types it decompiles, under the `larva:` scheme). The commands work on its files, and *New Project* and *Bind* offer it.

## Building the extension

```
npm install
npm run package          # makes larva-VERSION.vsix (without larva itself)
code --install-extension larva-0.8.0.vsix
```

While working on the toolchain, open this folder in VS Code and press F5. The extension uses `../artifacts/larva/larva.exe` when no larva is installed, then `../Larva.Cli/bin/Debug/net10.0/larva.dll`.
