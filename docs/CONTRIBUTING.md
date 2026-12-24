# Working on Yeti

This page is for people changing the engine. To make a game with it, start with the [guides](guides/index.md). The rules for engine code are in [AGENTS.md](https://github.com/dimxasnewfrozen/Yeti/blob/main/AGENTS.md).

## Build and test

You need the .NET 10 SDK or newer. From the repository's root:

```sh
dotnet build Yeti.slnx                                   # warnings are errors
dotnet format Yeti.slnx --verify-no-changes              # formatting and analyzers, as CI checks them
dotnet test                                              # every test that needs no window
dotnet run --project samples/Bounce.Server -- --ticks 120   # a headless smoke run
pwsh tools/check-headless.ps1                            # servers reference no graphics library
pwsh tools/check-sdk-boundary.ps1                        # samples use only Yeti's API
dotnet pack -c Release                                   # packages in artifacts/packages
```

**Tests that open windows** are skipped unless you ask for them: `YETI_GUI_TESTS=1 dotnet test --project tests/Yeti.Editor.Tests`. In PowerShell, set the variable first: `$env:YETI_GUI_TESTS = 1`.

**Native libraries.** FBX import and meshlet building use two small C libraries that aren't committed. Without them, FBX files don't convert and models ship without meshlets. Build them with `native/ufbx/build.ps1` and `native/meshoptimizer/build.ps1` (or the `build.sh` next to each).

## Continuous integration

`.github/workflows/ci.yml` runs on pushes to `main` and on pull requests. A newer push to a branch cancels the older run. On `main` the tests run twice, to catch flaky ones.

| Job | What it checks |
|---|---|
| `build` (Windows, Ubuntu) | Formatting, Release build, the headless and SDK-boundary checks, all tests, server smoke runs, packages, publishing samples |
| `editor` (Ubuntu) | The editor's self-checks and the YetiEditor smoke runs, on a virtual display with software OpenGL |
| `vulkan-lavapipe` (Ubuntu) | The SDL3 and native Vulkan backends on software Vulkan, with the validation layers, and screenshots compared with the previous run |
| `macos` | The build, the tests, every engine shader compiled for Metal, a signed `.app` |
| `package-e2e` (Ubuntu) | A game generated from the packed templates and engine, published and run |
| `publish-windows` | A generated game's `publish.cmd` under Windows PowerShell 5.1 |
| `docker` (Ubuntu) | The server images run as a non-root user and stop cleanly |
| `docs` | The documentation site builds |
| `forest-smoke-flow` | By hand only: the Forest sample played from start to finish |

A pull request that changes how things look on purpose needs the `look-change` label, so the screenshot comparison doesn't fail it.

## The documentation site

The guides in `docs/guides/` and the API reference, generated from the XML comments, build into a static site with [DocFX](https://dotnet.github.io/docfx/), which is pinned in `.config/dotnet-tools.json`:

```sh
bash docs/build-docs.sh                 # writes artifacts/docs/index.html
bash docs/build-docs.sh --serve         # the same, then serves it at http://localhost:8080
```

On Windows: `powershell -ExecutionPolicy Bypass -File docs/build-docs.ps1`. Use the script rather than a plain `dotnet docfx`, which can pick a build of the tool that needs a newer .NET.

**The website** is one static page, `docs/website/index.html`, with its pictures in `docs/website/site/`. The build puts it at the site's root, and the documentation's own overview is `docs/home.md`. Keep its claims in step with `README.md` and `docs/ROADMAP.md`.

`docs-pages.yml` publishes both to https://dimxasnewfrozen.github.io/Yeti/ on every push to `main`. A new repository needs it turned on once, under **Settings > Pages > Source: GitHub Actions**.

**Code in the guides is compiled.** Examples live in `*GuideExample*` tests next to the package they use. The how-to guides' code is `tests/Yeti.HowTo.Tests`, where a test checks that every code block in `docs/guides/how-to/` is part of that project. Change both together.
