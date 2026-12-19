using System.Diagnostics;

/// <summary>
/// <c>larva test</c>: the tests of the project you are in, built when something changed and run. A test is a method or a
/// function with <c>[Test]</c> or <c>[Case(…)]</c> (<c>System.Testing</c>), in any source of the project or in its
/// <c>Name.test.ant</c> files, which only this command compiles. The program that runs them is <c>bin/test/NAME</c>; its
/// exit code is larva's: 0 when none fails, 1 when one does, 2 when there is none to run.
/// </summary>
internal static class TestCommand
{
    public const string Usage = "usage: larva test [<project.queen|folder>] [--filter <text>] [--list] [--jobs <n>] [--report <file.xml>] [--rebuild] [build options]";

    public static int Run(string[] args)
    {
        string? where = null;
        bool rebuild = false;
        var options = new List<string>();
        var runner = new List<string>();
        for (int i = 0; i < args.Length; i++)
        {
            string argument = args[i];
            bool more = i + 1 < args.Length;
            if (argument == "--rebuild")
                rebuild = true;
            else if (argument == "--list")
                runner.Add(argument);
            else if (argument == "--filter" && more)
                runner.AddRange([argument, args[++i]]);
            else if (argument == "--jobs" && more && int.TryParse(args[i + 1], out int jobs) && jobs > 0)
                runner.AddRange([argument, args[++i]]);
            else if (argument == "--report" && more)
                runner.AddRange([argument, Path.GetFullPath(args[++i])]);
            else if (argument is "--backend" or "--core" or "--cpu" or "--borrowcheck" && more)
                options.AddRange([argument, args[++i]]);
            else if (argument is "--release" or "--timings" or "--no-cache" or ['-', 'O', >= '0' and <= '3'])
                options.Add(argument);
            else if (!argument.StartsWith('-') && where is null)
                where = argument;
            else
            {
                Console.Error.WriteLine(Usage);
                return 2;
            }
        }
        if (RunCommand.Find(where) is not { } queen)
        {
            Console.Error.WriteLine(where is null
                ? $"larva test: no project here ({Directory.GetCurrentDirectory()} and the folders above it have no .queen); make one with `larva new`"
                : $"larva test: {where} is not a project (a .queen file, or a folder with one)");
            return 2;
        }
        var diagnostics = new List<Larva.Build.QueenDiagnostic>();
        var project = Larva.Build.QueenProject.Load(queen, null, diagnostics, Hive.HiveResolver.Create());
        if (project is null || project.Kind == Larva.Build.ProjectKind.Profile)
        {
            foreach (var diagnostic in diagnostics)
                Console.Error.WriteLine(diagnostic);
            if (project is not null)
                Console.Error.WriteLine($"larva test: {project.Name} is a profile (type: profile): nothing to run");
            return 2;
        }
        // A project called `test` may build to the file `bin/test`: its tests go beside it.
        string folder = Path.Combine(project.Folder, "bin", "test");
        if (string.Equals(project.DefaultOutput(native: true), folder, StringComparison.OrdinalIgnoreCase))
            folder += "s";
        string output = Path.Combine(folder, project.Name + (OperatingSystem.IsWindows() ? ".exe" : ""));
        // As `larva run`: what it was built with is kept next to it. A build with options given here is not: the next one
        // without them builds again, so that what runs is what the project says.
        string fingerprint = RunCommand.Fingerprint(project, project.TestSources), stamp = output + RunCommand.StampExtension;
        if (rebuild || options.Count > 0 || !RunCommand.UpToDate(project, queen, output, [.. project.TestSources, .. BindProfile.StandardLibraryFiles("System.Testing")]) || RunCommand.ReadStamp(stamp) != fingerprint)
        {
            // The build's report goes to stderr: stdout is the tests'.
            var stdout = Console.Out;
            Console.SetOut(Console.Error);
            int built;
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(output)!);
                File.Delete(stamp);
                // For this machine, whatever the project is built for: that is where they run.
                built = SourceBuild.Build([queen, "--tests", "--target", "native", "-o", output, .. rebuild ? ["--rebuild"] : Array.Empty<string>(), .. options]);
            }
            finally
            {
                Console.SetOut(stdout);
            }
            if (built != 0)
                return 2;
            try
            {
                if (options.Count == 0)
                    File.WriteAllText(stamp, fingerprint);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                // Without the stamp the next run builds again: slower, never wrong.
            }
        }
        // In the project's folder, wherever larva was called from: a test finds its files in one place.
        var start = new ProcessStartInfo(output, runner) { UseShellExecute = false, WorkingDirectory = project.Folder };
        try
        {
            using var process = Process.Start(start)!;
            process.WaitForExit();
            return process.ExitCode;
        }
        catch (System.ComponentModel.Win32Exception e)
        {
            Console.Error.WriteLine($"larva test: cannot start {output}: {e.Message}");
            return 2;
        }
    }
}
