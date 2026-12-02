using Larva.Build.Profiles;

namespace Larva.Build.Tests;

/// <summary>
/// Where profiles come from: larva's own (built in), the global folders (<c>LARVA_PROFILES</c>), a repository's
/// (<c>.larva/profiles</c>), a project's own (<c>profiles/</c>) and its tools'; which one a place sees, what kind it is,
/// and what happens when a template changes, is broken, cannot be read or extends in a circle. Everything is in a
/// temporary folder; <c>LARVA_PROFILES</c> and the tools' folders are put back after each fact.
/// </summary>
public sealed class ProfileCatalogTests : IDisposable
{
    private readonly string root = TestEnvironment.TempFolder("profile-catalog");
    private readonly string? profilesBefore = Environment.GetEnvironmentVariable("LARVA_PROFILES");
    private readonly Func<string, IEnumerable<string>>? toolsBefore = ProfileCatalog.ToolFolders;

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LARVA_PROFILES", profilesBefore);
        ProfileCatalog.ToolFolders = toolsBefore;
        ProfileCatalog.Invalidate();
        try { Directory.Delete(root, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string At(string relative) => Path.GetFullPath(Path.Combine(root, relative));

    /// <summary>Writes <c>folder/name/template.tqueen</c> declaring profile <paramref name="name"/> with one chunk.</summary>
    private string Template(string folder, string name, string chunk = "A", string? text = null)
    {
        string file = At(Path.Combine(folder, name, ProfileCatalog.TemplateFile));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text ?? $"tqueen 1.0;\nprofile {name}: \"{name} from {folder}\"\nchunk {chunk}:\n   k: INT\n");
        return file;
    }

    private void Global(params string[] folders) =>
        Environment.SetEnvironmentVariable("LARVA_PROFILES", string.Join(Path.PathSeparator, folders.Select(At)));

    // ── names ──

    [Fact]
    public void A_queen_files_name_is_its_profiles()
    {
        Assert.Equal("project", ProfileCatalog.NameOf("project.queen"));
        Assert.Equal("nest", ProfileCatalog.NameOf("some/where/nest.queen"));
        Assert.Equal("nest", ProfileCatalog.NameOf("C:\\some\\where\\nest.queen"));
        Assert.Equal("Nest", ProfileCatalog.NameOf("Nest.QUEEN"));
        Assert.Equal("a.b", ProfileCatalog.NameOf("a.b.queen"));
        Assert.Equal("nest", ProfileCatalog.NameOf("folder/nest.queen/"));
        Assert.Null(ProfileCatalog.NameOf(".queen"));
        Assert.Null(ProfileCatalog.NameOf("nest.tqueen"));
        Assert.Null(ProfileCatalog.NameOf("nest.queen.txt"));
        Assert.Null(ProfileCatalog.NameOf("queen"));
        Assert.Null(ProfileCatalog.NameOf(""));
        Assert.Equal("template.tqueen", ProfileCatalog.TemplateFile);
        Assert.Equal(".queen", ProfileCatalog.Extension);
        Assert.Equal(".tqueen", ProfileCatalog.TemplateExtension);
    }

    [Fact]
    public void Larvas_own_profiles_are_built_in()
    {
        Assert.Equal(["package", "project"], ProfileCatalog.BuiltIn);
        Assert.Equal("builtin:project", ProfileCatalog.SourceOf("project"));
        Assert.Equal("builtin", ProfileCatalog.KindOf("project"));
        Assert.Equal("builtin", ProfileCatalog.KindOf("package", At("anywhere")));
        Assert.StartsWith("tqueen 1.0;", ProfileCatalog.TextOf("project"), StringComparison.Ordinal);
        Assert.Contains("profile package extends project", ProfileCatalog.TextOf("package"), StringComparison.Ordinal);
        var project = ProfileCatalog.Get("project")!;
        Assert.Equal("builtin:project", project.File);
        Assert.Equal(["PROJ", "BUILD", "DEPS", "SOURCES", "FILES", "RESOURCES", "HIVE", "TOOLS"], project.Chunks.Select(c => c.Name));
        Assert.True(project.AllowsOtherChunks);
        Assert.Same(project, ProfileCatalog.Get("package")!.Base);
        Assert.Empty(ProfileCatalog.ProblemsOf("project"));
        Assert.Empty(ProfileCatalog.ProblemsOf("package"));
        // The same profile each time it is asked for.
        Assert.Same(project, ProfileCatalog.Get("project"));
        Assert.Same(project, ProfileCatalog.ForFile(At("x/project.queen")));
    }

    [Fact]
    public void Project_files_are_those_of_larvas_own_profiles_that_extend_project()
    {
        Assert.Equal(["project.queen", "package.queen"], ProfileCatalog.ProjectFileNames);
        Assert.True(ProfileCatalog.IsProjectFile("a/project.queen"));
        Assert.True(ProfileCatalog.IsProjectFile("a/package.queen"));
        Assert.False(ProfileCatalog.IsProjectFile("a/nest.queen"));
        Assert.False(ProfileCatalog.IsProjectFile("a/project.txt"));
        Assert.False(ProfileCatalog.IsProjectFile("a/project"));
    }

    [Fact]
    public void A_name_that_could_not_be_a_folders_is_no_profile()
    {
        Global("global");
        Template("global", "shop");
        Assert.NotNull(ProfileCatalog.Get("shop"));
        Assert.Null(ProfileCatalog.Get(""));
        Assert.Null(ProfileCatalog.Get("../global/shop"));
        Assert.Null(ProfileCatalog.Get("global/shop"));
        Assert.Null(ProfileCatalog.Get("global\\shop"));
        Assert.Null(ProfileCatalog.Get("shop.v2"));
        Assert.Null(ProfileCatalog.Get(".."));
        Assert.Null(ProfileCatalog.Get("gone"));
        Assert.Empty(ProfileCatalog.ProblemsOf("gone"));
        Assert.Null(ProfileCatalog.SourceOf("gone"));
        Assert.Null(ProfileCatalog.TextOf("gone"));
        Assert.Null(ProfileCatalog.KindOf("gone"));
        Assert.Null(ProfileCatalog.ForFile(At("x/gone.queen")));
        Assert.Null(ProfileCatalog.ForFile(At("x/notqueen.txt")));
    }

    // ── places ──

    [Fact]
    public void The_global_folders_are_LARVA_PROFILES_in_order_then_the_one_next_to_larva()
    {
        Global("first", "second");
        Assert.Equal([At("first"), At("second"), LarvaFolders.Beside("profiles")], ProfileCatalog.Folders);
        Assert.Equal(ProfileCatalog.Folders, ProfileCatalog.FoldersFor(null));
        Environment.SetEnvironmentVariable("LARVA_PROFILES", null);
        Assert.Equal([LarvaFolders.Beside("profiles")], ProfileCatalog.Folders);
        Environment.SetEnvironmentVariable("LARVA_PROFILES", $" {At("only")} {Path.PathSeparator}{Path.PathSeparator}");
        Assert.Equal([At("only"), LarvaFolders.Beside("profiles")], ProfileCatalog.Folders);

        Global("first", "second");
        string inFirst = Template("first", "shop", "FIRST");
        Template("second", "shop", "SECOND");
        Template("second", "depot");
        // The first folder that has it.
        Assert.NotNull(ProfileCatalog.Get("shop")!.Chunk("FIRST"));
        Assert.Equal(inFirst, ProfileCatalog.SourceOf("shop"));
        Assert.Equal(inFirst, ProfileCatalog.Get("shop")!.File);
        Assert.Equal("global", ProfileCatalog.KindOf("shop"));
        Assert.Equal("global", ProfileCatalog.KindOf("depot", At("anywhere/at/all")));
        Assert.Equal(File.ReadAllText(inFirst), ProfileCatalog.TextOf("shop"));
        Assert.Equal(["depot", "package", "project", "shop"], ProfileCatalog.Names());
        // A folder without a template is not a profile.
        Directory.CreateDirectory(At("first/empty"));
        Assert.DoesNotContain("empty", ProfileCatalog.Names());
    }

    [Fact]
    public void A_place_sees_its_tools_its_projects_and_its_repositorys_profiles_before_the_global_ones()
    {
        Directory.CreateDirectory(At("repo/.git"));
        File.WriteAllText(At("repo/project.queen"), "queen 1.0;\nchunk PROJ:\n");
        Directory.CreateDirectory(At("repo/app/src"));
        Directory.CreateDirectory(At("outside"));
        Global("global");
        ProfileCatalog.ToolFolders = near => near.StartsWith(At("repo"), StringComparison.OrdinalIgnoreCase) ? [At("tools/one"), At("tools/two")] : [];
        string tool = Template("tools/two", "shop", "TOOL");
        string own = Template("repo/profiles", "shop", "PROJECT");
        string nearer = Template("repo/app/.larva/profiles", "shop", "NEARER");
        string repository = Template("repo/.larva/profiles", "shop", "REPOSITORY");
        Template(".larva/profiles", "shop", "ABOVE");
        string global = Template("global", "shop", "GLOBAL");
        string here = At("repo/app/src");

        Assert.Equal([At("tools/one"), At("tools/two"), At("repo/profiles"), At("repo/app/.larva/profiles"), At("repo/.larva/profiles"), At("global"), LarvaFolders.Beside("profiles")], ProfileCatalog.FoldersFor(here).Select(Path.GetFullPath));
        // A file's place is its folder's.
        Assert.Equal(ProfileCatalog.FoldersFor(here), ProfileCatalog.FoldersFor(Path.Combine(here, "shop.queen")));

        string Chunk(string? near) => ProfileCatalog.Get("shop", near)!.Chunks.Single().Name;
        Assert.Equal(("TOOL", tool, "tool"), (Chunk(here), ProfileCatalog.SourceOf("shop", here), ProfileCatalog.KindOf("shop", here)));
        File.Delete(tool);
        Assert.Equal(("PROJECT", own, "project"), (Chunk(here), ProfileCatalog.SourceOf("shop", here), ProfileCatalog.KindOf("shop", here)));
        File.Delete(own);
        Assert.Equal(("NEARER", nearer, "repository"), (Chunk(here), ProfileCatalog.SourceOf("shop", here), ProfileCatalog.KindOf("shop", here)));
        // From the repository's top, the folder below is not on the way.
        Assert.Equal(("REPOSITORY", repository, "repository"), (Chunk(At("repo")), ProfileCatalog.SourceOf("shop", At("repo")), ProfileCatalog.KindOf("shop", At("repo"))));
        File.Delete(nearer);
        File.Delete(repository);
        // Not above the repository's top: the global one.
        Assert.Equal(("GLOBAL", global, "global"), (Chunk(here), ProfileCatalog.SourceOf("shop", here), ProfileCatalog.KindOf("shop", here)));
        // Outside the repository (no `.git` on the way up): every `.larva/profiles` up to the top of the disk.
        Assert.Equal("ABOVE", Chunk(At("outside")));
        Assert.Equal("repository", ProfileCatalog.KindOf("shop", At("outside")));
        // Without a place: the global ones only.
        Assert.Equal("GLOBAL", Chunk(null));
        Assert.Equal(ProfileCatalog.ForFile(Path.Combine(here, "shop.queen")), ProfileCatalog.Get("shop", here));
    }

    [Fact]
    public void A_failed_tool_lookup_can_still_find_a_global_profile()
    {
        string global = Template("global", "shop");
        Environment.SetEnvironmentVariable("LARVA_PROFILES", At("global"));
        ProfileCatalog.ToolFolders = _ => throw new IOException("tool store unavailable");

        Assert.Equal(global, ProfileCatalog.SourceOf("shop", At("app")));
        Assert.Equal("global", ProfileCatalog.KindOf("shop", At("app")));
    }

    [Fact]
    public void A_repository_marked_by_a_git_file_stops_the_search_too()
    {
        Directory.CreateDirectory(At("worktree/app"));
        File.WriteAllText(At("worktree/.git"), "gitdir: elsewhere");
        Template(".larva/profiles", "shop", "ABOVE");
        Template("worktree/.larva/profiles", "depot");
        Assert.Null(ProfileCatalog.Get("shop", At("worktree/app")));
        Assert.NotNull(ProfileCatalog.Get("depot", At("worktree/app")));
        Assert.Contains("depot", ProfileCatalog.Names(At("worktree/app")));
        Assert.DoesNotContain("shop", ProfileCatalog.Names(At("worktree/app")));
        Assert.DoesNotContain("depot", ProfileCatalog.Names());
    }

    [Fact]
    public void Only_the_global_folders_may_replace_one_of_larvas_own_profiles()
    {
        Directory.CreateDirectory(At("repo/.git"));
        ProfileCatalog.ToolFolders = _ => [At("tools")];
        Template("tools", "project", "TOOL");
        Template("repo/.larva/profiles", "project", "REPOSITORY");
        Template("repo/profiles", "project", "PROJECT");
        File.WriteAllText(At("repo/project.queen"), "queen 1.0;\nchunk PROJ:\n");
        Assert.Equal("builtin:project", ProfileCatalog.SourceOf("project", At("repo")));
        Assert.NotNull(ProfileCatalog.Get("project", At("repo"))!.Chunk("PROJ"));

        Global("global");
        string replaced = Template("global", "project", "MINE", "tqueen 1.0;\nprofile project: \"This machine's projects\"\nchunk PROJ:\n   name: TEXT\nchunk MINE:\n   k: INT\n");
        // (What was read before is forgotten, as when a template is saved: `package` was read with the other `project`.)
        ProfileCatalog.Invalidate();
        try
        {
            Assert.Equal(replaced, ProfileCatalog.SourceOf("project", At("repo")));
            Assert.Equal("global", ProfileCatalog.KindOf("project"));
            Assert.NotNull(ProfileCatalog.Get("project")!.Chunk("MINE"));
            // `package` extends the `project` this machine has.
            Assert.NotNull(ProfileCatalog.Get("package")!.Chunk("MINE"));
            Assert.True(ProfileCatalog.IsProjectFile("x/project.queen"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("LARVA_PROFILES", profilesBefore);
            ProfileCatalog.Invalidate();
        }
        Assert.Equal("builtin:project", ProfileCatalog.SourceOf("project"));
        Assert.Null(ProfileCatalog.Get("package")!.Chunk("MINE"));
    }

    [Fact]
    public void A_tool_store_that_cannot_be_read_brings_nothing()
    {
        Global("global");
        Template("global", "shop", "GLOBAL");
        foreach (Exception failure in new Exception[] { new IOException("the store is locked"), new UnauthorizedAccessException("not yours"), new FormatException("a broken tools file") })
        {
            ProfileCatalog.ToolFolders = _ => throw failure;
            Assert.Equal([At("global"), LarvaFolders.Beside("profiles")], ProfileCatalog.FoldersFor(At("anywhere")));
            Assert.NotNull(ProfileCatalog.Get("shop", At("anywhere"))!.Chunk("GLOBAL"));
        }
        ProfileCatalog.ToolFolders = null;
        Assert.Equal([At("global"), LarvaFolders.Beside("profiles")], ProfileCatalog.FoldersFor(At("anywhere")));
    }

    // ── reading ──

    [Fact]
    public void A_template_is_read_once_and_again_when_its_file_changes()
    {
        Global("global");
        string file = Template("global", "shop", "FIRST");
        var first = ProfileCatalog.Get("shop")!;
        Assert.Same(first, ProfileCatalog.Get("shop"));
        Assert.NotNull(first.Chunk("FIRST"));

        // Changed (its time of writing tells): read again.
        Template("global", "shop", "SECOND");
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddMinutes(5));
        var second = ProfileCatalog.Get("shop")!;
        Assert.NotSame(first, second);
        Assert.NotNull(second.Chunk("SECOND"));
        Assert.Same(second, ProfileCatalog.Get("shop"));

        // Forgotten: read again, though nothing changed.
        ProfileCatalog.Invalidate();
        var third = ProfileCatalog.Get("shop")!;
        Assert.NotSame(second, third);
        Assert.NotNull(third.Chunk("SECOND"));

        // Gone.
        File.Delete(file);
        Assert.Null(ProfileCatalog.Get("shop"));
    }

    [Fact]
    public void A_templates_problems_are_kept_with_what_could_be_read()
    {
        Global("global");
        string file = Template("global", "shop", text: "tqueen 1.0;\nprofile store: \"A store\"\nchunk SHOP:\n   size: WHOLE\n   name: TEXT\n");
        Assert.Equal(["TQ003 2:9 the profile is named after its folder: `profile shop`, not `store`", "TQ024 4:10 `WHOLE` is not a type (TEXT, IDENTIFIER, NAME, TYPE, BYTES, INT, NUMBER, BOOL, VERSION, PATH, RPATH, APATH, FILE, FOLDER, GLOB, URL, REGEX, LIST, or `[a, b]`)"],
            Told.Show(ProfileCatalog.ProblemsOf("shop")));
        Assert.All(ProfileCatalog.ProblemsOf("shop"), p => Assert.Equal(file, p.File));
        Assert.Equal(["name"], ProfileCatalog.Get("shop")!.Chunk("SHOP")!.Keys.Select(k => k.Name));

        // No header: no profile, and its problem.
        Template("global", "broken", text: "profile broken: \"x\"\n");
        Assert.Null(ProfileCatalog.Get("broken"));
        Assert.Equal(["TQ001 1:1 a .tqueen file starts with `tqueen <version>;` (as in `tqueen 1.0;`)"], Told.Show(ProfileCatalog.ProblemsOf("broken")));
        // It is still a profile's name here.
        Assert.Contains("broken", ProfileCatalog.Names());
    }

    [Fact]
    public void A_template_that_cannot_be_read_is_no_profile()
    {
        Global("global");
        string file = Template("global", "shop");
        using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Null(ProfileCatalog.Get("shop"));
            Assert.Empty(ProfileCatalog.ProblemsOf("shop"));
            Assert.Null(ProfileCatalog.TextOf("shop"));
            // It is there, all the same.
            Assert.Equal(file, ProfileCatalog.SourceOf("shop"));
        }
        Assert.NotNull(ProfileCatalog.Get("shop"));
    }

    [Fact]
    public void A_profile_extends_the_one_its_place_sees()
    {
        Directory.CreateDirectory(At("repo/.git"));
        Global("global");
        Template("global", "base", "GLOBAL_BASE");
        Template("repo/.larva/profiles", "base", "REPOSITORY_BASE");
        Template("global", "shop", text: "tqueen 1.0;\nprofile shop extends base: \"A shop\"\nchunk SHOP:\n   k: INT\n");
        Template("global", "kiosk", text: "tqueen 1.0;\nprofile kiosk extends project: \"A kiosk\"\nchunk KIOSK:\n   k: INT\n");
        Template("global", "lost", text: "tqueen 1.0;\nprofile lost extends nowhere: \"Lost\"\n");

        var shop = ProfileCatalog.Get("shop")!;
        Assert.Equal(["GLOBAL_BASE", "SHOP"], shop.Chunks.Select(c => c.Name));
        Assert.Same(ProfileCatalog.Get("base"), shop.Base);
        Assert.Empty(ProfileCatalog.ProblemsOf("shop"));
        // One of larva's own.
        var kiosk = ProfileCatalog.Get("kiosk")!;
        Assert.True(kiosk.Is("project"));
        Assert.NotNull(kiosk.Chunk("PROJ"));
        // …which does not make its files what a folder's project is looked for by.
        Assert.DoesNotContain("kiosk.queen", ProfileCatalog.ProjectFileNames);
        Assert.Equal(["TQ004 2:22 no profile `nowhere` to extend"], Told.Show(ProfileCatalog.ProblemsOf("lost")));
        Assert.Null(ProfileCatalog.Get("lost")!.Base);
    }

    [Fact]
    public void Profiles_that_extend_each_other_in_a_circle_stop_at_the_one_seen_again()
    {
        Global("global");
        Template("global", "ring", text: "tqueen 1.0;\nprofile ring extends chain: \"Ring\"\nchunk RING:\n   k: INT\n");
        Template("global", "chain", text: "tqueen 1.0;\nprofile chain extends ring: \"Chain\"\nchunk CHAIN:\n   k: INT\n");
        var ring = ProfileCatalog.Get("ring")!;
        // `chain` could not extend `ring` (being read): it is `ring`'s base, with no base of its own.
        Assert.Equal(["CHAIN", "RING"], ring.Chunks.Select(c => c.Name));
        Assert.Null(ring.Base!.Base);
        Assert.Empty(ProfileCatalog.ProblemsOf("ring"));
        Assert.Equal(["TQ004 2:23 no profile `ring` to extend"], Told.Show(ProfileCatalog.ProblemsOf("chain")));
    }
}
