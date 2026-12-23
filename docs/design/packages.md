# Packages: adding engine features without code

Yeti's optional features (physics, navigation, AI, ...) are separate packages. This is how the editor adds, sets up and removes them, and how the finished game loads them (M25 step 3a, D-080).

## Goals
- Adding a feature needs no code. Doing it in code still works, and code wins.
- The published game doesn't need the editor and never scans folders. It works with single-file publishing, and with trimming as far as Yeti supports it (off by default, see PUBLISHING.md).
- Changes to a game's files are small, readable and easy to review.

## A package describes itself: `yeti.package.json`
One file per feature, next to the feature's main project (`src/Yeti.Physics3D/yeti.package.json`). The editor embeds them, so its list needs no network and no loaded game.

```json
{
  "id": "navigation",
  "name": "Navigation",
  "summary": "Characters that find their way: navmeshes in 3D, grids in 2D.",
  "guide": "navigation",
  "requires": [],
  "files": [".navmesh"],
  "parts": [
    { "package": "Yeti.Navigation", "in": "shared", "plugin": "Yeti.Navigation.NavigationPlugin", "settings": ["Yeti.Navigation.NavigationConfig"] },
    { "package": "Yeti.Navigation.Physics3D", "in": "shared", "with": ["physics3d"],
      "plugin": "Yeti.Navigation.Physics3D.NavigationPhysics3DPlugin",
      "needs": ["Yeti.Navigation.NavigationPlugin, Yeti.Navigation", "Yeti.Physics3D.Physics3DPlugin, Yeti.Physics3D"] }
  ]
}
```

| Key | Meaning |
|---|---|
| `requires` | Packages that are added with it, by id |
| `files` | Asset file types only this package reads, for the "still used" check |
| `parts[].package` | The NuGet package, and the assembly's name |
| `parts[].in` | The project that gets it: `shared`, `client`, `server`, or `editor` (YetiEditor itself, and the client's Debug build when that has the in-game editor) |
| `parts[].with` | Only while these packages are in the project too: bridges between two features |
| `parts[].plugin` | The `IPlugin` to add there; needs a parameterless constructor |
| `parts[].needs` | Plugins (`type, assembly`) that must be in the app first. Without them the plugin is left out of that app |
| `parts[].settings` | Settings types shown as a form |
| `parts[].initial` | Settings written when the package is added; `{project}` is the project's name |
| `parts[].preview` | A client part that YetiEditor adds too, so Play shows it |

## A project records its choices
`yeti.project.json` is the source of truth. Only values that differ from the defaults are saved:

```json
"packages": [
  { "id": "physics3d", "settings": { "Yeti.Physics3D.Physics3DConfig": { "Gravity": [0, -20, 0] } } }
]
```

`"inCode": true` marks settings for a package that the game adds in code.

From that the editor keeps two things in step, whenever a package changes and whenever a project opens:
1. **References** in the `.csproj` files, in the style the project already uses (`YetiReference`, `ProjectReference` or `PackageReference`). They are text edits, so formatting and comments stay.
2. **`YetiPackages.g.cs`** in the shared, client and server projects. It is ordinary C# and belongs in source control. A module initializer hands the plugins and settings to `ProjectPackages` in Yeti.Core.

Generated C# names the plugin types directly. So the compiler checks them, the trimmer sees them, nothing is looked up by name, and building outside the editor (`dotnet build`, CI) gives the same game.

Alternatives considered:
- **Reading `yeti.project.json` at run time** needs reflection by name, which trimming and single-file publishing break.
- **An MSBuild task** hides the code and needs a JSON parser inside the build.
- **Editing the game's own C#** can't be done safely.

## Loading
- `App` adds the registered plugins when it starts, after everything the game's code added. A plugin type that is already there is skipped, so it is never added twice.
- Plugins ask `ProjectPackages.Settings` for their settings. Settings passed in code come first, then the project's, then the defaults. So `app.AddPlugin<Physics3DPlugin>()` in code still uses the form's values, and `new Physics3DPlugin(config)` doesn't.
- `AppConfig.UseProjectPackages = false` turns it off for an app (a tool or a test).
- YetiEditor loads the game's shared assembly, which registers its packages like any app. It adds the `editor` and `preview` parts itself.
- Code that needs a package's resources while plugins are being built calls `app.AddPlugin<T>()` first, which is always safe.

## Third-party packages (M27)
Nothing is built for them yet. The description is data, `package` is a NuGet id, and settings and plugins go through public API, so an outside package can carry the same file. Versions, search and consent are still open.
