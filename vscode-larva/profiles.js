// Queen profiles in VS Code: what the language server says a place sees (`larva/profiles`) and a profile's template
// (`larva/profile`), a view that lists them, a command that makes a repository's own profile and one that opens the
// profile of the queen file open (a built-in one read-only, under the `larva-profile:` scheme).
const path = require('path');
const fs = require('fs');

/** The names larva keeps for itself: a repository or a tool cannot make profiles of these names. */
const BUILT_IN = ['project', 'package'];

/** Why `name` cannot name a new profile, or null when it can. */
function profileNameProblem(name) {
  if (!/^[a-z][a-z0-9-]{0,63}$/.test(name)) {
    return 'a profile is named with lower-case letters, digits and `-` (as its files are: `nest.queen`)';
  }
  if (BUILT_IN.includes(name)) {
    return `\`${name}\` is larva's own profile`;
  }
  return null;
}

/** Where a repository's own profile goes: `<root>/.larva/profiles/<name>/template.tqueen`. */
function profileTemplatePath(root, name) {
  return path.join(root, '.larva', 'profiles', name, 'template.tqueen');
}

/** A new profile's template: one chunk, one key, the way to go on. */
function profileSkeleton(name) {
  return [
    'tqueen 1.0;',
    '',
    `profile ${name}: "What a ${name}.queen says."`,
    '',
    `/// What a ${name}.queen sets.`,
    'chunk SETTINGS:',
    '   /// What this key says.',
    '   name: TEXT  example "value"',
    '',
    '// Types: TEXT, IDENTIFIER, NAME, INT(0..3), NUMBER, BOOL, VERSION, PATH, RPATH, APATH, FILE(.ext), FOLDER, GLOB,',
    '// URL, REGEX("…"), [a, b], LIST(T), A | B. After the type: = default, required, many, only when …,',
    '// required when …, deprecated "…", example "…".',
    '',
  ].join('\n');
}

/** How a profile's place reads in the view. */
function kindLabel(kind) {
  return { builtin: 'larva', project: 'this project', tool: 'tool', repository: 'repository', global: 'installed' }[kind] || kind || '';
}

/**
 * The editor side: needs `vscode` and a function that gives the language client (null while it is not running).
 * Returns what activate() registers.
 */
function register(vscode, getClient) {
  // Built-in profiles' text, by the virtual URI that shows it.
  const builtIn = new Map();
  const changed = new vscode.EventEmitter();

  function activeUri() {
    const editor = vscode.window.activeTextEditor;
    return editor && editor.document.uri.scheme === 'file' ? editor.document.uri.toString() : undefined;
  }

  async function show(profile) {
    if (profile.file) {
      const document = await vscode.workspace.openTextDocument(profile.file);
      await vscode.window.showTextDocument(document, { preview: true });
      return;
    }
    // A built-in profile: its text, read-only.
    const uri = vscode.Uri.parse(`larva-profile:/${profile.name}/template.tqueen`);
    builtIn.set(uri.toString(), profile.text);
    const document = await vscode.workspace.openTextDocument(uri);
    await vscode.languages.setTextDocumentLanguage(document, 'tqueen');
    await vscode.window.showTextDocument(document, { preview: true });
  }

  async function openProfile(name) {
    const client = getClient();
    if (!client) {
      vscode.window.showWarningMessage('Larva: the language server is not running.');
      return;
    }
    const uri = activeUri();
    if (!name && !(uri && uri.toLowerCase().endsWith('.queen'))) {
      vscode.window.showWarningMessage('Larva: open a queen file (project.queen, nest.queen…) first.');
      return;
    }
    const profile = await client.sendRequest('larva/profile', name ? { uri, name } : { uri });
    if (!profile) {
      vscode.window.showWarningMessage(name ? `Larva: no profile \`${name}\` here.` : 'Larva: no profile has this file\'s name.');
      return;
    }
    await show(profile);
  }

  async function newProfile() {
    const folders = vscode.workspace.workspaceFolders || [];
    if (folders.length === 0) {
      vscode.window.showWarningMessage('Larva: open a folder first (the profile goes in its .larva/profiles).');
      return;
    }
    const folder = folders.length === 1 ? folders[0]
      : await vscode.window.showWorkspaceFolderPick({ placeHolder: 'Repository the profile is for' });
    if (!folder) {
      return;
    }
    const name = await vscode.window.showInputBox({
      prompt: 'Profile name (its files are <name>.queen)',
      validateInput: (value) => profileNameProblem(value),
    });
    if (!name) {
      return;
    }
    const file = profileTemplatePath(folder.uri.fsPath, name);
    if (!fs.existsSync(file)) {
      fs.mkdirSync(path.dirname(file), { recursive: true });
      fs.writeFileSync(file, profileSkeleton(name));
    }
    const document = await vscode.workspace.openTextDocument(file);
    await vscode.window.showTextDocument(document);
    changed.fire();
  }

  // The view: the profiles the active file's place sees (else the workspace's).
  const view = {
    onDidChangeTreeData: changed.event,
    getTreeItem(profile) {
      const item = new vscode.TreeItem(profile.name, vscode.TreeItemCollapsibleState.None);
      item.description = kindLabel(profile.kind);
      item.tooltip = `${profile.name}.queen — ${profile.description || ''}\n${profile.file || 'built into larva'}`;
      item.iconPath = new vscode.ThemeIcon(profile.kind === 'builtin' ? 'lock' : 'symbol-namespace');
      item.command = { command: 'larva.openProfile', title: 'Open Profile', arguments: [profile.name] };
      return item;
    },
    async getChildren(parent) {
      const client = getClient();
      if (parent || !client) {
        return [];
      }
      try {
        return (await client.sendRequest('larva/profiles', { uri: activeUri() })) || [];
      } catch (_) {
        return [];
      }
    },
  };

  return [
    vscode.workspace.registerTextDocumentContentProvider('larva-profile', {
      provideTextDocumentContent: (uri) => builtIn.get(uri.toString()) || '',
    }),
    vscode.window.registerTreeDataProvider('larvaProfiles', view),
    vscode.commands.registerCommand('larva.openProfile', (name) => openProfile(typeof name === 'string' ? name : undefined)),
    vscode.commands.registerCommand('larva.newProfile', () => newProfile()),
    vscode.commands.registerCommand('larva.refreshProfiles', () => changed.fire()),
    // What a place sees changes with the file open, a template saved, a project's tools.
    vscode.window.onDidChangeActiveTextEditor(() => changed.fire()),
    vscode.workspace.onDidSaveTextDocument((document) => {
      if (/\.(tqueen|queen)$/i.test(document.fileName) || /hive\.lock$/i.test(document.fileName)) {
        changed.fire();
      }
    }),
    changed,
  ];
}

module.exports = { profileNameProblem, profileTemplatePath, profileSkeleton, kindLabel, register, BUILT_IN };
