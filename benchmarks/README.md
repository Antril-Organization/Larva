# Benchmarks

The same programs in Antril and in other languages: how long each one takes and how much memory it holds.

| Benchmark | What it measures |
| --- | --- |
| `binary-trees` | Many small objects made and dropped |
| `fannkuch` | Loops over small arrays of integers |
| `n-body` | Floating-point arithmetic on objects' fields |
| `spectral-norm` | Floating-point loops over arrays |
| `json` | JSON written and read into objects |
| `regex` | Regular expressions over a log |
| `http` | An HTTP server answering 8 clients over kept connections |

C has no `json`, `regex` or `http`: its library has none of them.

```shell
python benchmarks/run.py                      # all of them, in every language found
python benchmarks/run.py n-body json          # only those
python benchmarks/run.py --quick              # small inputs, once: whether they build and agree (CI runs this)
python benchmarks/run.py --out results.json   # the results, as JSON
```

## Rules

- Each program is what someone would write in that language with its standard library, on one thread, with the same
  algorithm and the same data structures in all of them. `http` is the exception: its server and its 8 clients run at once,
  in one process.
- No program is tuned for the machine: no SIMD by hand, no memory pools, no unsafe code, no compiler flags beyond the
  usual optimized build (`larva build --release`, `clang -O3`, `dotnet build -c Release`).
- All the programs of a benchmark write the same text. `run.py` fails when one does not.
- A time is the whole process's, its start and the runtime's included: the best of five runs (fewer when a program takes
  long). Memory is the most the process held.

## Numbers to publish

Close what else uses the processor, and run all of them at once on one machine: times of two machines do not compare.
The results of a release go in antril.org's benchmarks page (`docs/larva/internals/benchmarks.md` in AntrilWeb), with the machine,
the versions and the date that `--out` writes; `run.py --tables results.json` writes its tables.
