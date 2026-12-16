namespace Larva.Cli.Tests;

/// <summary>
/// <c>larva new</c> over templates of the test's own (<c>LARVA_TEMPLATES</c>): a project written in a language from a
/// template's code, a template of files only, a template packed as an installation ships it, and what the command says
/// when a template or what it is asked cannot be used.
/// </summary>
public sealed class NewCommandTests : IDisposable
{
    private readonly string? previousTemplates = Environment.GetEnvironmentVariable("LARVA_TEMPLATES");
    private readonly Bench bench = new("new");
    private readonly string templates;

    /// <summary>The larva processes of these tests inherit the templates' folder from this one.</summary>
    public NewCommandTests()
    {
        templates = bench.Folder("templates");
        bench.Folder(Path.Combine("templates", "Shop Files"), ("template.json", """{"name":"Shop Files","description":"A shop","type":"profile"}"""),
            (Path.Combine("files", "{{name}}.txt"), "name {{Name}} / {{name}}\n"));
        bench.Folder(Path.Combine("templates", "Empty Files"), ("template.json", """{"type":"profile"}"""));
        bench.Folder(Path.Combine("templates", "No Code"), ("template.json", """{"description":"Nothing to write"}"""));
        bench.Folder(Path.Combine("templates", "Tiny Lib"), ("template.json", """{"name":"Tiny Lib","type":"library","namespace":"Tiny"}"""),
            (Path.Combine("src", "Thing.ant"), "into namespace Tiny\n{\n\tpublic class Thing { public Size() : i32 { return 1; } }\n}\ninto namespace Tiny.Parts\n{\n\tpublic class Part { }\n}\n"));
        Environment.SetEnvironmentVariable("LARVA_TEMPLATES", templates);
    }

    public void Dispose() => Environment.SetEnvironmentVariable("LARVA_TEMPLATES", previousTemplates);

    [Fact]
    public void New_without_a_template_lists_the_templates_and_the_languages()
    {
        string list = bench.In("work").Ok("new");
        Assert.Contains("Templates (larva new <template> [Name] [--lang <language>]):", list);
        // By identifier (a `-` for each space), with its description, else its name.
        Assert.Contains("  Shop-Files     A shop", list);
        Assert.Contains("  Empty-Files    Empty Files", list);
        Assert.Contains("  No-Code        Nothing to write", list);
        Assert.Contains("Languages (--lang):", list);
        Assert.Contains("  antril      Antril 0.8.0 (.ant)", list);
        Assert.Equal(list, bench.In("work").Ok("new", "--list"));
    }

    [Fact]
    public void A_template_whose_manifest_cannot_be_read_is_said_and_left_out()
    {
        string manifest = Path.Combine(bench.Folder(Path.Combine("templates", "Broken"), ("template.json", "{ not json")), "template.json");
        string list = bench.In("work").Ok("new");
        Assert.Contains($"larva: {manifest}: ", list);
        Assert.DoesNotContain("  Broken", list);
        Assert.Contains("  Shop-Files", list);
    }

    [Fact]
    public void A_template_there_is_not_and_too_many_words_are_errors()
    {
        var larva = bench.In("work");
        var (code, output) = larva.Run("new", "Nothing");
        Assert.Equal(1, code);
        Assert.Contains("larva new: no template `Nothing` (installed: Empty-Files, No-Code, Shop-Files, Tiny-Lib, ", output);

        (code, output) = larva.Run("new", "Tiny-Lib", "One", "Two");
        Assert.Equal(2, code);
        Assert.Contains("usage:\n       larva new ", output.ReplaceLineEndings("\n"));
        Assert.Contains("larva new <template> [<Name>] [--lang <language>] [-o <folder>] [--force]", output);
    }

    [Fact]
    public void A_template_of_files_is_copied_with_its_names_filled_in()
    {
        var larva = bench.In("work");
        string folder = Path.Combine(bench.Folder("work"), "My_Shop");
        string output = larva.Ok("new", "Shop-Files", "My_Shop");
        Assert.Contains($"{folder}: Shop Files (my-shop.txt)", output);
        Assert.Equal("name My_Shop / my-shop\n", File.ReadAllText(Path.Combine(folder, "my-shop.txt")));

        // Never over a file that is there, unless told.
        File.WriteAllText(Path.Combine(folder, "my-shop.txt"), "mine");
        var (code, again) = larva.Run("new", "Shop-Files", "My_Shop");
        Assert.Equal(1, code);
        Assert.Contains($"larva new: {Path.Combine(folder, "my-shop.txt")} exists (--force writes over it)", again);
        Assert.Equal("mine", File.ReadAllText(Path.Combine(folder, "my-shop.txt")));
        larva.Ok("new", "Shop-Files", "My_Shop", "--force");
        Assert.Equal("name My_Shop / my-shop\n", File.ReadAllText(Path.Combine(folder, "my-shop.txt")));

        (code, output) = larva.Run("new", "Empty-Files", "Nothing");
        Assert.Equal(1, code);
        Assert.Contains("larva new: the template Empty-Files has no files (files/)", output);
        Assert.False(Directory.Exists(Path.Combine(bench.Folder("work"), "Nothing")));
    }

    [Fact]
    public void A_template_s_code_is_written_in_the_language_asked_under_the_project_s_name()
    {
        var larva = bench.In("work");
        string folder = Path.Combine(bench.Folder("work"), "made");
        // A name that is not an identifier becomes one; -o says where.
        string output = larva.Ok("new", "tiny lib", "9lives", "-o", "made", "--lang", "antril");
        Assert.Contains($"{folder}: Tiny Lib in Antril (_9lives.ant, project.queen)", output);
        Assert.Contains($"  larva build {Path.Combine("made", "project.queen")}", output);
        string queen = File.ReadAllText(Path.Combine(folder, "project.queen"));
        Assert.StartsWith("queen 1.0;\n\nchunk PROJ:\n   name: _9lives,\n   type: library,\n   version: v1.0\n\nchunk BUILD:\n", queen);
        // The template's namespace, and those under it, are the project's.
        string source = File.ReadAllText(Path.Combine(folder, "_9lives.ant"));
        Assert.Contains("into namespace _9lives\n", source.ReplaceLineEndings("\n"));
        Assert.Contains("into namespace _9lives.Parts\n", source.ReplaceLineEndings("\n"));
        Assert.Contains("Size() : i32 => 1;", source);
        Assert.DoesNotContain("Tiny", source);
        // What was written builds (a library for C is built for Windows only yet).
        if (OperatingSystem.IsWindows())
            Assert.Contains("no errors", bench.In(Path.Combine("work", "made")).Ok("build", "--check"));

        var (code, again) = larva.Run("new", "Tiny-Lib", "9lives", "-o", "made", "--lang", "antril");
        Assert.Equal(1, code);
        Assert.Contains($"larva new: {Path.Combine(folder, "_9lives.ant")} exists (--force writes over it)", again);
        larva.Ok("new", "Tiny-Lib", "9lives", "-o", "made", "--lang", "antril", "--force");
    }

    [Fact]
    public void A_language_that_is_not_installed_and_a_template_without_code_are_errors()
    {
        var larva = bench.In("work");
        var (code, output) = larva.Run("new", "Tiny-Lib", "Thing", "--lang", "klingon");
        Assert.Equal(2, code);
        Assert.Contains("larva new: no language `klingon` (installed: Antril (.ant))", output);

        (code, output) = larva.Run("new", "No-Code", "Thing", "--lang", "antril");
        Assert.Equal(1, code);
        Assert.Contains("larva new: the template No Code has no code (template.lva, or sources in src/ of an installed language)", output);
        Assert.False(Directory.Exists(Path.Combine(bench.Folder("work"), "Thing")));
    }

    [Fact]
    public void Pack_writes_a_template_as_an_installation_ships_it()
    {
        var larva = bench.In("work");
        string packed = Path.Combine(bench.Folder("work"), "packed");
        // Its code compiled (no sources: each project's language writes them), in a folder of its identifier in lower case.
        string output = larva.Ok("new", "--pack", Path.Combine(templates, "Tiny Lib"), "-o", "packed");
        Assert.Contains($"{Path.Combine("packed", "tiny-lib")}: Tiny-Lib (2 types)", output);
        Assert.Equal(["template.json", "template.lva"], Directory.GetFiles(Path.Combine(packed, "tiny-lib")).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        // A template of files: its manifest and its files as they are.
        output = larva.Ok("new", "--pack", Path.Combine(templates, "Shop Files"), "-o", "packed");
        Assert.Contains($"{Path.Combine("packed", "shop-files")}: Shop-Files (files)", output);
        Assert.Equal("name {{Name}} / {{name}}\n", File.ReadAllText(Path.Combine(packed, "shop-files", "files", "{{name}}.txt")));

        // The packed templates are templates: a project is made from the compiled one.
        Environment.SetEnvironmentVariable("LARVA_TEMPLATES", packed);
        Assert.Contains("Tiny Lib in Antril (Shipped.ant, project.queen)", larva.Ok("new", "tiny-lib", "Shipped", "--lang", "antril"));
        Assert.Contains("into namespace Shipped", File.ReadAllText(Path.Combine(bench.Folder("work"), "Shipped", "Shipped.ant")));
        Environment.SetEnvironmentVariable("LARVA_TEMPLATES", templates);

        var (code, wrong) = larva.Run("new", "--pack", Path.Combine(templates, "Tiny Lib"));
        Assert.Equal(2, code);
        Assert.Contains("usage: larva new --pack <template folder> -o <folder>", wrong);
        (code, wrong) = larva.Run("new", "--pack", Path.Combine(templates, "Nowhere"), "-o", "packed");
        Assert.Equal(1, code);
        Assert.Contains($"larva new: {Path.Combine(templates, "Nowhere")} has no template.json", wrong);
        (code, wrong) = larva.Run("new", "--pack", Path.Combine(templates, "No Code"), "-o", "packed");
        Assert.Equal(1, code);
        Assert.Contains("larva new: the template No Code has no code", wrong);
        Assert.False(Directory.Exists(Path.Combine(packed, "no-code")));
    }

    [Fact]
    public void A_template_s_views_and_files_go_into_the_project_with_its_name()
    {
        if (!WebComponentsTests.PackWritesViews())
            return; // the pack the tests use is older than views
        // Code that uses a view's class, the view, a file, and what to do next.
        bench.Folder(Path.Combine("templates", "Tiny Web"),
            ("template.json", """{"name":"Tiny Web","namespace":"Web","next":["cd {{Folder}}","larva run"]}"""),
            (Path.Combine("src", "Program.ant"), "into namespace Web\n{\n\tMain() { System.Console.WriteLine(new Hello().Greeting); }\n}\n"),
            (Path.Combine("src", "Hello.weave"), "<!--\n@namespace Other\n-->\n@namespace Web\n\n<p>{Greeting}</p>\n\n@code {\n\tpublic:\n\t\tstr Greeting = \"hi\";\n}\n"),
            (Path.Combine("files", "www", "{{name}}.html"), "<title>{{Name}}</title>\n"));
        // A file that is not text ({{Name}} in it, a NUL, bytes that are not UTF-8) goes as it is.
        byte[] logo = [.. "{{Name}}"u8, 0, 0xFF, 0xFE, 0x80];
        File.WriteAllBytes(Path.Combine(templates, "Tiny Web", "files", "www", "logo.bin"), logo);
        var larva = bench.In("work");
        string folder = Path.Combine(bench.Folder("work"), "My_Site");
        string output = larva.Ok("new", "Tiny-Web", "My_Site", "--lang", "antril").ReplaceLineEndings("\n");
        Assert.Contains($"{folder}: Tiny Web in Antril (Program.ant, Hello.weave, www/logo.bin, www/my-site.html, project.queen)\n  cd My_Site\n  larva run\n", output);
        Assert.Equal(logo, File.ReadAllBytes(Path.Combine(folder, "www", "logo.bin")));
        // The view as it is, in the project's namespace (not one in a comment); its class is not written as code.
        Assert.Equal("<!--\n@namespace Other\n-->\n@namespace My_Site\n\n<p>{Greeting}</p>\n\n@code {\n\tpublic:\n\t\tstr Greeting = \"hi\";\n}\n", File.ReadAllText(Path.Combine(folder, "Hello.weave")));
        string program = File.ReadAllText(Path.Combine(folder, "Program.ant"));
        Assert.Contains("into namespace My_Site", program);
        Assert.DoesNotContain("Hello\n", program.Replace("new Hello()", ""));
        Assert.Equal("<title>My_Site</title>\n", File.ReadAllText(Path.Combine(folder, "www", "my-site.html")));
        // `cd` goes to where the project is: the folder -o names, from here (in quotes, with a space in it).
        output = larva.Ok("new", "Tiny-Web", "Other_Site", "-o", Path.Combine("sites", "other"), "--lang", "antril").ReplaceLineEndings("\n");
        Assert.Contains($"\n  cd {Path.Combine("sites", "other")}\n  larva run\n", output);
        output = larva.Ok("new", "Tiny-Web", "Spaced_Site", "-o", Path.Combine("sites", "my site"), "--lang", "antril").ReplaceLineEndings("\n");
        Assert.Contains($"\n  cd \"{Path.Combine("sites", "my site")}\"\n  larva run\n", output);
        if (OperatingSystem.IsWindows())
            Assert.Contains("\nhi\n", "\n" + bench.In(Path.Combine("work", "My_Site")).Ok("run").ReplaceLineEndings("\n"));

        // Packed, its views and files go with its compiled code; a project made from it is the same.
        string packed = Path.Combine(bench.Folder("work"), "packed-web");
        larva.Ok("new", "--pack", Path.Combine(templates, "Tiny Web"), "-o", "packed-web");
        Assert.True(File.Exists(Path.Combine(packed, "tiny-web", "template.lva")));
        Assert.False(File.Exists(Path.Combine(packed, "tiny-web", "src", "Program.ant")));
        Assert.True(File.Exists(Path.Combine(packed, "tiny-web", "src", "Hello.weave")));
        Assert.True(File.Exists(Path.Combine(packed, "tiny-web", "files", "www", "{{name}}.html")));
        Environment.SetEnvironmentVariable("LARVA_TEMPLATES", packed);
        larva.Ok("new", "tiny-web", "Shipped_Site", "--lang", "antril");
        Environment.SetEnvironmentVariable("LARVA_TEMPLATES", templates);
        string shipped = Path.Combine(bench.Folder("work"), "Shipped_Site");
        Assert.Contains("\n@namespace Shipped_Site\n", File.ReadAllText(Path.Combine(shipped, "Hello.weave")));
        Assert.Equal("<title>Shipped_Site</title>\n", File.ReadAllText(Path.Combine(shipped, "www", "shipped-site.html")));
        Assert.Equal(logo, File.ReadAllBytes(Path.Combine(shipped, "www", "logo.bin")));
    }

    [Fact]
    public void The_web_app_template_makes_a_page_for_a_server_and_for_the_browser()
    {
        if (!WebComponentsTests.PackWritesViews())
            return; // the pack the tests use is older than views
        // Larva's own Web App (the Templates/ of this working copy).
        var larva = bench.In("work");
        string folder = Path.Combine(bench.Folder("work"), "Store");
        string output = larva.Ok("new", "Web-App", "Store", "--lang", "antril").ReplaceLineEndings("\n");
        Assert.Contains($"{folder}: Web App in Antril (Program.ant, Page.weave, wwwroot/index.html, project.queen)\n", output);
        Assert.Contains("  larva build --target wasm-llvm --entry Store.Browser.Start -o wwwroot/app.js\n", output);
        Assert.StartsWith("@namespace Store\n", File.ReadAllText(Path.Combine(folder, "Page.weave")).ReplaceLineEndings("\n"));
        Assert.Contains("<title>Store</title>", File.ReadAllText(Path.Combine(folder, "wwwroot", "index.html")));
        // Its program (the server) and its entry for the browser compile.
        var store = bench.In(Path.Combine("work", "Store"));
        Assert.Contains("no errors", store.Ok("build", "--check"));
        Assert.Contains("no errors", store.Ok("build", "--check", "--target", "wasm-llvm", "--entry", "Store.Browser.Start"));
    }
}
