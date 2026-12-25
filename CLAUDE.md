# Tralys.Networking

What it does: `README.md`. It is also the nuget.org page of all three packages, so it stays consumer-facing, and relative links break there. `docs/protocol.md` is the specification: behaviour and specification change together, and tests name its rules (S, M, T, C, H) and sections. This file covers working in the repo.

## Build and test

- `dotnet build Tralys.Networking.slnx`. Warnings are errors. On Linux it needs `gcc` and `git`, and the first build fetches the judges' sources, pinned, into `artifacts/`.
- `dotnet run --project tests/Tralys.Networking.Tests --no-build -- --treenode-filter '/*/*/((*)&(!BoundaryTests)&(!StressTests))/*'`, never `dotnet test`. Then the same with `'/*/*/(BoundaryTests|StressTests)/*'`, which takes every core. `'/*/*/StreamTests/*'` runs one class.
- `dotnet run --project tests/Tralys.Networking.Judge.Tests --no-build`, on Linux: our engines against somebody else's, on UDP and on TLS, in both roles. A difference is settled by the text of the standard, not by either side.
- `dotnet publish tests/Tralys.Networking.Aot.Smoke -c Release`, then run the published binary.
- `dotnet tool restore`, then `dotnet csharpier format <files>`. CI refuses unformatted ones.
- The full check is the steps in `.github/workflows/ci.yml`.

`TRALYS_SEEDS=20000` runs more seeds of two engines over a bad link than the usual 1,000, and scales the other seeded tests, the judges' too, alike. A failure names its seed, and `TRALYS_FIRST_SEED=<seed>` has every seeded test begin there. `TRALYS_STRESS_SECONDS=60` lengthens the stress tests, 2 seconds each.

`nightly.yml` sets all three, on every platform, from a first seed it draws and prints. Started by hand with `first_seed`, it repeats a night.

A test that waits on sockets or the machine's clock goes in `RealTime.Group`, which runs apart from those that take every core.

## Measure

The bench and the `workers` spike run on Linux only and pin threads to cores, so read them on an idle machine.

- `dotnet run -c Release --project bench/Tralys.Networking.Bench`: the server with 2,000 real clients on UDP, or on TLS with `--tls`. `flood` lets players log in while strangers open silent connections. A run that says `NOT VALID` did not deliver what it should measure.
- `dotnet run -c Release --project bench/Tralys.Networking.Spikes`: the experiments that chose speed control and the number of workers. Without arguments it lists them.

## Release

Give `CHANGELOG.md` a `## [version]` section, move every `PublicAPI.Unshipped.txt` entry into `PublicAPI.Shipped.txt`, then push `v<version>` from `master` and move `VersionPrefix` in `Directory.Build.props` on to the next version. `release.yml` runs CI with that version, publishes to nuget.org and cuts the GitHub Release from the section; a `-` in the tag makes a prerelease.

## Rules

- **Public API listing.** A public change fails the build (RS0016/RS0017) until `PublicAPI.Unshipped.txt` is updated: `dotnet format analyzers <csproj> --diagnostics RS0016 --severity warn`, then delete stale lines by hand. Every public member needs a `///` summary.
- **Time, randomness and threads come from outside.** `src/BannedSymbols.txt` names what to use instead of the system's. Otherwise a simulated run would not repeat.
- **`[FramePath]` code allocates nothing.** The analyzer rejects what would.

### The boundary

Everything the loop and a worker share lives in `Boundary/`, behind `IMemory`. Shipped code runs on `Hardware`. The tests run the same types on a model that tries every order x64 and .NET's memory model allow, in small scenarios.

- A field both threads touch is a `Cell` or `RefCell`, named in its constructor. A plain field shared by mistake reads as its initial value in the checker and fails a scenario there.
- A change to an ordering needs a scenario that fails without it: add the fault to `BoundaryTests`, which compiles the source with that edit and expects the checker to object. An edit whose text no longer matches the source fails too.
- x64 hides some of these faults, so passing the stress tests proves less than the checker does.
