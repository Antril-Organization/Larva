namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva types</c>, <c>larva show</c> and <c>larva search</c>: the catalog (System.Core, libraries, a program's sources or
/// its project) in a language's view or in Larva's own (<c>--lang hir</c>).
/// </summary>
public sealed class TypeCommandTests
{
    private const string Shapes = """
        into namespace Shapes
        {
        	public enum Color { Red, Green }

        	public class Point
        	{
        		public i32 X;
        		public i32 Y;
        		i32 hidden;

        		public Sum() : i32 { return X + Y; }
        	}

        	public Twice(i32 v) : i32 { return v * 2; }
        }

        """;

    /// <summary>A folder of the shared world with <c>shapes.ant</c> in it, and larva run there.</summary>
    private static (string Folder, LarvaProcess Larva) Sources(string name, string text = Shapes)
    {
        var world = ProjectWorld.Shared;
        string folder = Path.Combine(world.World.Root, name + "-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "shapes.ant"), text);
        return (folder, world.In(folder));
    }

    [Fact]
    public void Types_lists_the_namespaces_of_the_sources_and_of_the_core_library()
    {
        var (_, larva) = Sources("types");
        string all = larva.Ok("types", "shapes.ant");
        Assert.Contains("Shapes\n", all.ReplaceLineEndings("\n"));
        Assert.Contains("  public class Point", all);
        Assert.Contains("  public enum Color", all);
        Assert.Contains("  namespace System.Collections", all);

        // One namespace: only its types.
        string one = larva.Ok("types", "shapes.ant", "Shapes");
        Assert.Contains("  public class Point", one);
        Assert.DoesNotContain("System.Collections", one);

        // Larva's own view writes the same catalog its way.
        string hir = larva.Ok("types", "--lang", "hir", "shapes.ant", "Shapes");
        Assert.Contains("Point", hir);
        Assert.DoesNotContain("System.Collections", hir);
    }

    [Fact]
    public void Types_as_JSON_have_their_members_and_only_what_is_asked()
    {
        var (_, larva) = Sources("types-json");
        var all = System.Text.Json.Nodes.JsonNode.Parse(larva.Ok("types", "--json", "shapes.ant", "Shapes"))!;
        var types = all["types"]!.AsArray();
        System.Text.Json.Nodes.JsonNode Point(System.Text.Json.Nodes.JsonArray from) => from.Single(t => t!["fullName"]!.GetValue<string>() == "Shapes.Point")!;
        Assert.Equal("public class Point", Point(types)["declaration"]!.GetValue<string>());
        Assert.Contains(Point(types)["members"]!.AsArray(), m => m!["name"]!.GetValue<string>() == "hidden");
        var sum = Point(types)["members"]!.AsArray().Single(m => m!["name"]!.GetValue<string>() == "Sum")!;
        Assert.Equal("System.Int32", sum["type"]!["fullName"]!.GetValue<string>());
        Assert.Contains(types, t => t!["kind"]!.GetValue<string>() == "functions" && t["members"]!.AsArray().Any(m => m!["name"]!.GetValue<string>() == "Twice"));

        var usable = System.Text.Json.Nodes.JsonNode.Parse(larva.Ok("types", "--json", "--public", "shapes.ant", "Shapes"))!["types"]!.AsArray();
        Assert.DoesNotContain(Point(usable)["members"]!.AsArray(), m => m!["name"]!.GetValue<string>() == "hidden");
    }

    [Fact]
    public void Tokens_give_a_texts_parts_by_their_place_in_UTF8()
    {
        var (_, larva) = Sources("tokens", "// ñ\nreturn \"é\" ~~ // unfinished {");
        Assert.SkipWhen(larva.Run("tokens", "shapes.ant").Output.Contains("no request `tokens`"), "the Antril pack beside this repository is older than `larva tokens`");
        var tokens = System.Text.Json.Nodes.JsonNode.Parse(larva.Ok("tokens", "shapes.ant"))![0]!["tokens"]!.AsArray();
        string[] seen = [.. tokens.Select(t => $"{t!["start"]}+{t["length"]} {t["class"]?.ToString() ?? "-"}")];
        Assert.Equal(["0+5 comment", "6+6 keyword", "13+4 string", "18+1 -", "19+1 -", "21+15 comment"], seen);
        Assert.Contains("which file?", larva.Run("tokens").Output);
    }

    [Fact]
    public void Show_decompiles_a_type_to_the_language_of_the_sources()
    {
        var (_, larva) = Sources("show");
        string shown = larva.Ok("show", "shapes.ant", "Shapes.Point");
        Assert.Contains("into namespace Shapes", shown);
        Assert.Contains("public class Point", shown);
        Assert.Contains("Sum() : i32 => X + Y;", shown);
        Assert.Contains("hidden", shown);

        // --no-bodies: declarations only; --public: nothing that is not public.
        string declarations = larva.Ok("show", "--no-bodies", "--public", "shapes.ant", "Shapes.Point");
        Assert.Contains("Sum() : i32;", declarations);
        Assert.DoesNotContain("X + Y", declarations);
        Assert.DoesNotContain("hidden", declarations);
    }

    [Fact]
    public void Show_in_larva_s_own_view_is_asked_with_lang_hir()
    {
        var (_, larva) = Sources("show-hir");
        // The name of the view in any case.
        string shown = larva.Ok("show", "--lang", "HIR", "shapes.ant", "Shapes.Point");
        Assert.Contains("public class Shapes.Point : System.Any", shown);
        Assert.Contains("field X: i32", shown);
        Assert.Contains("method Sum() -> i32", shown);

        string color = larva.Ok("show", "--lang", "hir", "--no-bodies", "shapes.ant", "Shapes.Color");
        Assert.Contains("public enum Shapes.Color", color);
        Assert.Contains("static enumvalue Red: Shapes.Color", color);
    }

    [Fact]
    public void Show_names_the_type_it_does_not_find_and_asks_for_one_when_none_is_given()
    {
        var (_, larva) = Sources("show-missing");
        var (code, output) = larva.Run("show", "shapes.ant", "Shapes.Nothing");
        Assert.Equal(1, code);
        Assert.Contains("larva show: no type `Shapes.Nothing`", output);

        (code, output) = larva.Run("show", "shapes.ant");
        Assert.Equal(2, code);
        Assert.Contains("larva show: which type?", output);
    }

    [Fact]
    public void Search_finds_types_and_members_by_name_in_either_view()
    {
        var (_, larva) = Sources("search");
        string found = larva.Ok("search", "shapes.ant", "Twic");
        Assert.Contains("Twice(i32 v) : i32", found);
        Assert.DoesNotContain("Point", found);

        Assert.Contains("Shapes: public class Shapes.Point : System.Any", larva.Ok("search", "--lang", "hir", "shapes.ant", "Poin"));
    }

    [Fact]
    public void A_language_that_is_not_installed_has_no_view()
    {
        var (_, larva) = Sources("no-view");
        var (code, output) = larva.Run("types", "--lang", "klingon");
        Assert.Equal(2, code);
        Assert.Contains("larva: no view for the language `klingon` (hir; installed: Antril (.ant))", output);
    }

    [Fact]
    public void A_library_is_part_of_the_catalog_named_with_lib_or_by_itself()
    {
        var (folder, larva) = Sources("library");
        Assert.Contains("Shapes.dll", larva.Ok("lib", "-o", "Shapes.dll", "shapes.ant"));
        File.Delete(Path.Combine(folder, "shapes.ant"));

        // No sources: the view is the only language installed.
        string shown = larva.Ok("show", "--lib", "Shapes.dll", "Shapes.Color");
        Assert.Contains("public enum Color { Red, Green }", shown);
        // A compiled library given as a file is a library too.
        Assert.Contains("public enum Shapes.Color", larva.Ok("show", "--lang", "hir", "Shapes.dll", "Shapes.Color"));
        Assert.Contains("Twice", larva.Ok("search", "Shapes.dll", "Twic"));
    }

    [Fact]
    public void A_library_that_is_not_there_is_an_error()
    {
        var (_, larva) = Sources("no-library");
        var (code, output) = larva.Run("show", "--lib", "Missing.dll", "Shapes.Point");
        Assert.Equal(1, code);
        Assert.Contains("larva: cannot read Missing.dll: not found", output);
    }

    [Fact]
    public void A_library_that_is_not_an_assembly_is_an_error_in_larva_s_view()
    {
        var (folder, larva) = Sources("junk-library");
        File.WriteAllText(Path.Combine(folder, "Junk.lva"), "junk");
        var (code, output) = larva.Run("show", "--lang", "hir", "--lib", "Junk.lva", "Shapes.Point");
        Assert.Equal(1, code);
        Assert.Contains("larva: cannot read ", output);
        Assert.Contains("Junk.lva", output);
        Assert.Contains("not a Larva HIR assembly (.lva)", output);
    }

    [Fact]
    public void A_library_that_is_not_an_assembly_is_an_error_of_one_line_in_a_language_s_view()
    {
        var (folder, larva) = Sources("junk-library-view");
        File.WriteAllText(Path.Combine(folder, "Junk.lva"), "junk");
        var (code, output) = larva.Run("show", "--lib", "Junk.lva", "Shapes.Point");
        Assert.Equal(1, code);
        Assert.Contains("Junk.lva", output);
        Assert.Contains("not a Larva HIR assembly (.lva)", output);
        Assert.DoesNotContain("   at ", output);
    }

    [Fact]
    public void Sources_that_do_not_compile_show_their_errors_and_no_catalog()
    {
        var (_, larva) = Sources("broken", "into namespace Bad { public F() : i32 { return nope; } }\n");
        var (code, output) = larva.Run("types", "shapes.ant");
        Assert.Equal(1, code);
        Assert.Contains("shapes.ant(1,48): error AN2033: unknown name `nope`", output);
        Assert.DoesNotContain("System.Collections", output);
    }

    [Fact]
    public void A_project_gives_its_sources_to_the_catalog()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("shapes", "queen 1.0;\n\nchunk PROJ:\n   name: Shapes,\n   type: library\n", ("shapes.ant", Shapes));
        var larva = world.In(Path.GetDirectoryName(queen)!);
        Assert.Contains("Twice(i32 v) : i32", larva.Ok("search", "project.queen", "Twic"));
        Assert.Contains("  public class Point", larva.Ok("types", queen, "Shapes"));
    }

    [Fact]
    public void A_project_with_errors_shows_them_and_no_catalog()
    {
        var world = ProjectWorld.Shared;
        string queen = world.Project("shapeless", "queen 1.0;\n\nchunk PROJ:\n   name: Shapes,\n   type: nonsense\n", ("shapes.ant", Shapes));
        var larva = world.In(Path.GetDirectoryName(queen)!);
        var (code, output) = larva.Run("types", "project.queen");
        Assert.Equal(1, code);
        Assert.Contains("project.queen(5,10): error QN124: `type` is `exe`, `library`, `tool`, `plugin` or `profile`, not `nonsense`", output);
        Assert.DoesNotContain("System.Collections", output);

        // A project that is not there.
        (code, output) = larva.Run("types", Path.Combine("nowhere", "project.queen"));
        Assert.Equal(1, code);
        Assert.Contains("error QN101: cannot read the project", output);
    }
}
