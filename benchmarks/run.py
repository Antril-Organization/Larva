#!/usr/bin/env python3
"""Larva's benchmarks: the same programs in Antril, C, C# and Python, built, checked against each other and timed.

    python benchmarks/run.py                      every benchmark in every language found here
    python benchmarks/run.py n-body json          only those
    python benchmarks/run.py --tables r.json      the Markdown tables of what --out r.json wrote (antril.org's page)
    python benchmarks/run.py --quick              small inputs, once: whether they build and agree (what CI runs)
    python benchmarks/run.py --out results.json   the results as JSON (what the website shows)

Every program of a benchmark must write the same text; one that does not is an error. A result is the best of the runs'
wall times, the process's start included, and the most memory it held. Each program runs alone, one after another: close
what else uses the processor before taking numbers to publish.

larva is the one on the PATH unless --larva says another; the C compiler is clang (--clang), or cc where there is none.
"""
import argparse
import ctypes
import json
import os
import platform
import shutil
import subprocess
import sys
import tempfile
import time
from pathlib import Path

HERE = Path(__file__).resolve().parent
EXE = ".exe" if os.name == "nt" else ""

# Each benchmark: what it measures, its input, and a small one to check it.
BENCHMARKS = {
    "binary-trees": ("Many small objects made and dropped", 18, 8),
    "fannkuch": ("Loops over small arrays of integers", 10, 7),
    "n-body": ("Floating-point arithmetic on objects' fields", 5_000_000, 1000),
    "spectral-norm": ("Floating-point loops over arrays", 2000, 100),
    "json": ("JSON written and read into objects", 200_000, 100),
    "regex": ("Regular expressions over a log", 200_000, 100),
    "http": ("An HTTP server answering 8 clients over kept connections", 5000, 20),
}
LANGUAGES = {"antril": "main.ant", "c": "main.c", "csharp": "main.cs", "python": "main.py"}

PROJECT = """<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType>
<TargetFramework>net{version}</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable>
<AssemblyName>main</AssemblyName><InvariantGlobalization>true</InvariantGlobalization></PropertyGroup></Project>"""


def call(command, **options):
    """Runs a build step; its output only when it fails."""
    done = subprocess.run([str(c) for c in command], capture_output=True, text=True, encoding="utf-8", errors="replace",
                          stdin=subprocess.DEVNULL, **options)
    if done.returncode != 0:
        raise SystemExit(f"{' '.join(str(c) for c in command)}\n{done.stdout}{done.stderr}")
    return done.stdout


def find_clang(given):
    candidates = [given, "clang", r"C:\Program Files\LLVM\bin\clang.exe" if os.name == "nt" else None, "cc"]
    return next((found for c in candidates if c and (found := shutil.which(c))), None)


def c_environment():
    """The environment clang finds C's headers and libraries in: on Windows, what Visual Studio's own prompt sets."""
    where = Path(os.environ.get("ProgramFiles(x86)", "")) / "Microsoft Visual Studio/Installer/vswhere.exe"
    if os.name != "nt" or "INCLUDE" in os.environ or not where.exists():
        return None
    found = call([where, "-prerelease", "-products", "*", "-find", r"VC\Auxiliary\Build\vcvars64.bat"]).splitlines()
    if not found:
        return None
    script = found[0]
    text = subprocess.run(f'cmd /d /s /c ""{script}" >nul && set"', capture_output=True, text=True, errors="replace",
                          stdin=subprocess.DEVNULL).stdout
    return dict(line.split("=", 1) for line in text.splitlines() if "=" in line.lstrip("="))


def peak_memory(process):
    """Waits for the process: the most bytes it held."""
    if os.name == "nt":
        from ctypes import wintypes

        class Counters(ctypes.Structure):
            _fields_ = [("cb", wintypes.DWORD), ("faults", wintypes.DWORD)] + [
                (n, ctypes.c_size_t) for n in ("peak", "now", "a", "b", "c", "d", "e", "f")]

        process.wait()
        counters = Counters(cb=ctypes.sizeof(Counters))
        get = ctypes.WinDLL("psapi").GetProcessMemoryInfo
        get.argtypes = [wintypes.HANDLE, ctypes.c_void_p, wintypes.DWORD]
        if not get(int(process._handle), ctypes.byref(counters), counters.cb):
            raise OSError("GetProcessMemoryInfo failed")
        return counters.peak
    _, status, usage = os.wait4(process.pid, 0)
    process.returncode = os.waitstatus_to_exitcode(status)
    return usage.ru_maxrss * (1 if sys.platform == "darwin" else 1024)


def run(command):
    """One run: its seconds, its peak memory and what it wrote."""
    with tempfile.TemporaryFile() as out:
        start = time.perf_counter()
        process = subprocess.Popen([str(c) for c in command], stdin=subprocess.DEVNULL, stdout=out, stderr=subprocess.STDOUT)
        memory = peak_memory(process)
        seconds = time.perf_counter() - start
        out.seek(0)
        text = out.read().decode("utf-8", "replace").replace("\r\n", "\n")
    if process.returncode != 0:
        raise SystemExit(f"{command[0]} ended with {process.returncode}:\n{text}")
    return seconds, memory, text


def main():
    sys.stdout.reconfigure(encoding="utf-8")
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("names", nargs="*", help=f"of {', '.join(BENCHMARKS)}")
    parser.add_argument("--languages", default=",".join(LANGUAGES))
    parser.add_argument("--quick", action="store_true")
    parser.add_argument("--runs", type=int, default=5)
    parser.add_argument("--out", type=Path)
    parser.add_argument("--larva", default="larva", help="the larva command, with its arguments")
    parser.add_argument("--larva-options", default="", help="more options for larva build")
    parser.add_argument("--clang")
    parser.add_argument("--tables", type=Path, metavar="RESULTS", help="run nothing: the tables, in Markdown, of what --out wrote")
    options = parser.parse_args()
    if options.tables:
        tables(json.loads(options.tables.read_text(encoding="utf-8")), options.languages.split(","))
        return
    names = options.names or list(BENCHMARKS)
    if unknown := [n for n in names if n not in BENCHMARKS]:
        parser.error(f"not a benchmark: {', '.join(unknown)}")
    wanted = options.languages.split(",")
    if unknown := [n for n in wanted if n not in LANGUAGES]:
        parser.error(f"not a language: {', '.join(unknown)}")

    larva = options.larva.split()
    if found := shutil.which(larva[0]):
        larva[0] = os.path.abspath(found)
    clang = find_clang(options.clang)
    c_env = c_environment() if clang and "c" in wanted else None
    versions = {}
    if "antril" in wanted:
        versions["antril"] = call([*larva, "--version"]).strip()
    if "c" in wanted and clang:
        versions["c"] = call([clang, "--version"]).splitlines()[0]
    if "csharp" in wanted and shutil.which("dotnet"):
        versions["csharp"] = ".NET " + call(["dotnet", "--version"]).strip()
    if "python" in wanted:
        versions["python"] = f"{platform.python_implementation()} {platform.python_version()}"
    for language in wanted:
        if language not in versions:
            print(f"{language}: not found here, left out")

    results = {}
    wrong = []
    with tempfile.TemporaryDirectory(prefix="larva-benchmarks-") as made:
        for name in names:
            what, full, small = BENCHMARKS[name]
            size = small if options.quick else full
            print(f"\n{name} {size}: {what}", flush=True)
            expected = None
            results[name] = {"what": what, "input": size, "languages": {}}
            for language in versions:
                source = HERE / name / LANGUAGES[language]
                if not source.exists():
                    continue
                program = Path(made) / f"{name}-{language}{EXE}"
                if language == "antril":
                    call([*larva, "build", "--release", *options.larva_options.split(), "-o", program, source], cwd=made)
                elif language == "c":
                    call([clang, "-O3", "-o", program, source, *([] if os.name == "nt" else ["-lm"])], env=c_env)
                elif language == "csharp":
                    folder = Path(made) / f"{name}-csharp"
                    folder.mkdir()
                    version = ".".join(versions["csharp"].split()[1].split(".")[:2])
                    (folder / "main.csproj").write_text(PROJECT.format(version=version), encoding="utf-8")
                    shutil.copy(source, folder / "main.cs")
                    call(["dotnet", "build", "-c", "Release", "-nologo", "-v", "q", "-o", folder / "out"], cwd=folder)
                    program = folder / "out" / f"main{EXE}"
                command = [sys.executable, "-I", source, size] if language == "python" else [program, size]
                taken = []
                for _ in range(1 if options.quick else options.runs):
                    taken.append(run(command))
                    # A slow program's noise is small next to it.
                    if sum(t[0] for t in taken) > 30:
                        break
                text = taken[0][2]
                expected = text if expected is None else expected
                if any(t[2] != expected for t in taken):
                    wrong.append(f"{name} in {language} wrote:\n{text}where the first wrote:\n{expected}")
                seconds, memory = min(t[0] for t in taken), min(t[1] for t in taken)
                results[name]["languages"][language] = {"seconds": round(seconds, 4), "memory": memory, "runs": len(taken)}
                print(f"  {language:8} {seconds:9.3f} s {memory / 2 ** 20:9.1f} MB", flush=True)
    if wrong:
        raise SystemExit("\n" + "\n".join(wrong))
    if options.out:
        data = {"date": time.strftime("%Y-%m-%d"), "system": f"{platform.system()} {platform.release()}", "processor": processor(),
                "versions": versions, "benchmarks": results}
        options.out.write_text(json.dumps(data, indent=2) + "\n", encoding="utf-8", newline="\n")


def tables(data, languages):
    """The times and the memory of the results, as two Markdown tables."""
    shown = [l for l in languages if l in data["versions"]]
    titles = {"antril": "Antril", "c": "C", "csharp": "C#", "python": "Python"}
    for of in (lambda r: f"{r['seconds']:.2f} s", lambda r: f"{r['memory'] / 2 ** 20:.1f} MB"):
        print("\n| | " + " | ".join(titles[l] for l in shown) + " |")
        print("| --- |" + " ---: |" * len(shown))
        for name, result in data["benchmarks"].items():
            print(f"| `{name}` {result['input']:,} | " + " | ".join(of(result["languages"][l]) if l in result["languages"] else "–" for l in shown) + " |")


def processor():
    """The processor's name."""
    if os.name == "nt":
        import winreg
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as key:
            return winreg.QueryValueEx(key, "ProcessorNameString")[0].strip()
    try:
        for line in Path("/proc/cpuinfo").read_text().splitlines():
            if line.startswith("model name"):
                return line.split(":", 1)[1].strip()
    except OSError:
        pass
    return platform.processor() or platform.machine()


if __name__ == "__main__":
    main()
