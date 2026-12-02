using Larva.Build;
using Larva.Build.Profiles;

/// <summary>
/// A <c>type: profile</c> project: what <c>larva build</c> (and <c>larva run</c>) does with it. It compiles nothing: each
/// template (<c>profiles/&lt;name&gt;/template.tqueen</c>) is read (its TQ problems), and every queen file of the project
/// (its examples: <c>examples/shop.queen</c>; not project.queen) is checked against the profile its name chooses, as the
/// project sees it (its own profiles first).
/// </summary>
internal static class ProfileProject
{
    /// <summary>Checks the project's templates and queen files: 0 when nothing has an error, 1 otherwise.</summary>
    public static int Check(QueenProject project, string command)
    {
        var diagnostics = new List<QueenDiagnostic>();
        string own = Path.Combine(project.Folder, ProfileCatalog.ProjectFolder);
        var templates = Directory.Exists(own)
            ? Directory.GetDirectories(own).Select(d => Path.Combine(d, ProfileCatalog.TemplateFile)).Where(File.Exists).Order(StringComparer.Ordinal).ToList()
            : [];
        if (templates.Count == 0)
            diagnostics.Add(new QueenDiagnostic("QN150", $"a profile project has its profiles in `{ProfileCatalog.ProjectFolder}/<name>/{ProfileCatalog.TemplateFile}`: there is none", project.File, 1, 1));
        foreach (string template in templates)
        {
            string name = Path.GetFileName(Path.GetDirectoryName(template))!;
            if (ProfileCatalog.BuiltIn.Contains(name))
                diagnostics.Add(new QueenDiagnostic("QN151", $"`{name}` is larva's own profile: a project cannot make one of that name", template, 1, 1));
            ProfileParser.Parse(File.ReadAllText(template), template, name, diagnostics, other => ProfileCatalog.Get(other, project.Folder));
        }
        // The project's queen files (not its own project.queen, not build output or hidden folders): its examples.
        var files = QueenFiles(project.Folder).Where(f => !string.Equals(f, project.File, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (string file in files)
        {
            if (ProfileCatalog.ForFile(file) is not { } profile)
            {
                diagnostics.Add(new QueenDiagnostic("QN140", $"no profile is named `{ProfileCatalog.NameOf(file)}` (the project's: {string.Join(", ", templates.Select(t => Path.GetFileName(Path.GetDirectoryName(t))))})", file, 1, 1));
                continue;
            }
            if (QueenParser.Parse(File.ReadAllText(file), file, diagnostics) is { } document)
                QueenValidator.Validate(document, profile, diagnostics);
        }
        foreach (var diagnostic in diagnostics)
            Console.Error.WriteLine(diagnostic);
        int errors = diagnostics.Count(d => d.IsError);
        Console.WriteLine($"{project.Name}: {templates.Count} profile(s) and {files.Count} queen file(s) checked ({command}: a profile project compiles nothing){(errors > 0 ? $", {errors} error(s)" : "")}");
        return errors > 0 ? 1 : 0;
    }

    private static IEnumerable<string> QueenFiles(string folder)
    {
        foreach (string file in Directory.EnumerateFiles(folder, "*" + ProfileCatalog.Extension).Order(StringComparer.Ordinal))
            yield return Path.GetFullPath(file);
        foreach (string sub in Directory.EnumerateDirectories(folder).Order(StringComparer.Ordinal))
        {
            string name = Path.GetFileName(sub);
            if (name.StartsWith('.') || name is "bin" or "obj")
                continue;
            foreach (string file in QueenFiles(sub))
                yield return file;
        }
    }
}
