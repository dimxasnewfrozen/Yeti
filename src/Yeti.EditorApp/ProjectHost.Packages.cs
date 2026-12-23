using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text.Json.Nodes;
using Yeti.Editor;

namespace Yeti.EditorApp;

/// <summary>
/// The project's packages: applies what the <see cref="PackagesPanel"/> asks for to the project's files, builds every
/// project it touched, and reloads. When the build fails nothing reloads, and the change can be undone.
/// </summary>
internal sealed partial class ProjectHost : ICreateHost
{
    private const string GuideUrl = "https://dimxasnewfrozen.github.io/Yeti/guides/";

    /// <summary>A change to the packages that didn't build.</summary>
    /// <param name="What">"add 3D physics".</param>
    /// <param name="Change">The edits, to take back.</param>
    /// <param name="Errors">The first build errors.</param>
    public sealed record FailedPackageChange(string What, ProjectChange Change, string[] Errors);

    private readonly Dictionary<Assembly, PackageNeed?> _needs = [];
    private readonly HashSet<PackageInfo> _usedByScene = [];
    private PackagesPanel _packagesPanel = null!;
    private Task<int>? _packageBuild;
    private (string What, ProjectChange Change) _packageChange;
    private string? _checkedScene;

    /// <summary>The project's packages, read again after each change.</summary>
    public PackageProject Packages { get; private set; } = null!;

    /// <summary>Whether a build, a run or a publish is under way, so the packages can't change now.</summary>
    public bool PackagesBusy => BuildBusy || Publishing;

    /// <summary>The last change, while it doesn't build and wasn't undone or kept.</summary>
    public FailedPackageChange? FailedChange { get; private set; }

    /// <summary>Why the last change couldn't be made at all, or null.</summary>
    public string? PackageError { get; private set; }

    private void AddPackagesPanel(EditorExtensions extensions)
    {
        ReadPackages();
        _packagesPanel = new PackagesPanel(this, _app);
        extensions.AddPanel(_packagesPanel, EditorDock.Right);
        extensions.NeededPackage = type => _needs.TryGetValue(type.Assembly, out var need) ? need : _needs[type.Assembly] = NeedOf(type.Assembly);
    }

    /// <summary>Reads the packages from the project's files.</summary>
    private void ReadPackages()
    {
        _project.Packages = YetiProject.Load(_project.FilePath).Packages;
        Packages = new PackageProject(_project, PackageCatalog.Yeti, part => part.Find(part.Plugin!) is { } plugin && PackageHost.IsAddedInCode(_app, plugin));
        _needs.Clear();
    }

    private PackageNeed? NeedOf(Assembly assembly) =>
        Packages.OwnerOf(assembly.GetName().Name) is { } package && Packages.StateOf(package) == PackageState.NotAdded
            ? new PackageNeed(package.Name, () => AddPackage(package))
            : null;

    /// <summary>Opens a guide on the documentation site.</summary>
    public static void OpenGuide(string guide) => ShellOpen($"{GuideUrl}{guide}.html");

    // ------------------------------------------------------------------ changes

    private string? _createAfterReload;
    private int _createWaited;

    /// <inheritdoc />
    public string? Missing(IReadOnlyList<string> packages)
    {
        var names = packages.Select(id => Packages.Find(id)!).Where(p => Packages.StateOf(p) == PackageState.NotAdded).Select(static p => p.Name).ToArray();
        return names.Length switch { 0 => null, 1 => names[0], _ => string.Join(", ", names[..^1]) + " and " + names[^1] };
    }

    /// <inheritdoc />
    public void AddThenCreate(IReadOnlyList<string> packages, string item)
    {
        var missing = packages.Select(id => Packages.Find(id)!).Where(p => Packages.StateOf(p) == PackageState.NotAdded).ToArray();
        if (missing.Length == 0) return;
        ChangePackages("add " + Missing(packages), () =>
        {
            _createAfterReload = item;
            return Packages.Add(missing);
        }, missing[0], reveal: false);
    }

    /// <summary>Creates what the last reload was for, once the view has drawn.</summary>
    private void CreateAfterReload()
    {
        if (_session?.Create is not { } name || _state.Ui is not { } ui || ++_createWaited < 3) return;
        _session.Create = null;
        _session.Dirty = false; // restored by now
        _session.Save(_project);
        if (_app.Resources.Get<EditorExtensions>().CreateItems.Find(c => c.Name == name) is { } entry) ui.Create(entry);
    }

    public void AddPackage(PackageInfo package) => ChangePackages("add " + package.Name, () => Packages.Add(package), package);

    public void RemovePackage(PackageInfo package) => ChangePackages("remove " + package.Name, () => Packages.Remove(package), package);

    public void SavePackageSettings(PackageInfo package, IReadOnlyDictionary<string, JsonObject?> settings) =>
        ChangePackages("change the settings of " + package.Name, () => Packages.SaveSettings(package, settings), package);

    /// <summary>The files that use a package, or the bridges it brought.</summary>
    public List<PackageUsage.Use> FindUses(PackageInfo package)
    {
        var assemblies = new List<Assembly>();
        foreach (var name in Packages.AssembliesOnlyFor(package))
        {
            try { assemblies.Add(Assembly.Load(name)); }
            catch (Exception e) when (e is FileNotFoundException or FileLoadException or BadImageFormatException) { _log.Add($"Can't look for uses of {name}: {e.Message}", OutputKind.Warning); }
        }
        return PackageUsage.Find(_project, assemblies, package.Files);
    }

    private void ChangePackages(string what, Func<ProjectChange> plan, PackageInfo package, bool reveal = true)
    {
        if (PackagesBusy)
        {
            _context?.SetStatus("Wait for the build, run or publish under way.");
            return;
        }
        _state.ConfirmUnsaved($"{what} (Don't Save carries the changes over, still unsaved)", () =>
        {
            PackageError = null;
            FailedChange = null;
            _createAfterReload = null;
            if (reveal) _packagesPanel.Reveal(package);
            ProjectChange change;
            try
            {
                change = plan();
                if (!change.Apply())
                {
                    _context?.SetStatus("Nothing to change.");
                    return;
                }
                ReadPackages();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                PackageError = $"Couldn't {what}: {e.Message}";
                _log.Add(PackageError, OutputKind.Error);
                _state.ShowPanel(PackagesPanel.WindowTitle);
                return;
            }
            var files = change.Files.ToArray();
            _log.Add($"Packages: {what}. Changed {string.Join(", ", files.Select(f => Path.GetRelativePath(_project.Directory, f)))}.");
            _packageChange = (what, change);
            _reloadStarted = DateTime.UtcNow.Ticks;
            _log.ResetErrorCount();
            _context?.SetStatus("Building...");
            _packageBuild = BuildChangedAsync(files);
        });
    }

    /// <summary>Builds what the editor loads, then the client and the server if their own files changed.</summary>
    private async Task<int> BuildChangedAsync(string[] files)
    {
        var code = await Dotnet.BuildAsync(_project.BuildProjectPath, _log);
        foreach (var project in (string?[])[_project.ClientProjectPath, _project.ServerProjectPath])
            if (code == 0 && project != null && files.Any(f => Path.GetDirectoryName(f) == Path.GetDirectoryName(project))) code = await Dotnet.BuildAsync(project, _log);
        return code;
    }

    /// <summary>Every frame: reloads once a change has built, or shows why it didn't.</summary>
    private void PollPackageBuild()
    {
        if (_packageBuild is not { IsCompleted: true } build) return;
        _packageBuild = null;
        if (build is { IsCompletedSuccessfully: true, Result: 0 })
        {
            FinishReload();
            return;
        }
        var errors = build.Exception is { } e ? [e.GetBaseException().Message] : _log.ErrorTexts();
        FailedChange = new FailedPackageChange(_packageChange.What, _packageChange.Change, errors);
        _context?.SetStatus($"Couldn't {_packageChange.What}: the build failed");
        _state.ShowPanel(PackagesPanel.WindowTitle);
        if (_smokeStage > 0) SmokeDone(false, $"the build failed after: {_packageChange.What}: {string.Join("; ", errors)}");
    }

    public void UndoPackageChange()
    {
        if (FailedChange is not { } failed) return;
        try
        {
            var kept = failed.Change.Undo();
            FailedChange = null;
            _createAfterReload = null;
            ReadPackages();
            if (kept.Count > 0) PackageError = $"Changed again since, so not undone: {string.Join(", ", kept.Select(f => Path.GetRelativePath(_project.Directory, f)))}.";
            _log.Add($"Packages: undid \"{failed.What}\".");
            _context?.SetStatus("Undone: the project is as it was");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            PackageError = "Couldn't undo the change: " + e.Message;
        }
    }

    public void KeepPackageChange() => FailedChange = null;

    /// <summary>
    /// Brings a project's references and generated code in line with its <c>yeti.project.json</c> before a build, in case
    /// that was edited by hand or merged. Nothing is written when they agree.
    /// </summary>
    public static void SyncPackages(string projectFile, OutputLog log)
    {
        try
        {
            var project = YetiProject.Load(projectFile);
            var change = new PackageProject(project, PackageCatalog.Yeti).Sync();
            if (change.Apply()) log.Add($"Packages: updated {string.Join(", ", change.Files.Select(f => Path.GetRelativePath(project.Directory, f)))} from {YetiProject.FileName}.");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            log.Add("Couldn't check the project's packages: " + e.Message, OutputKind.Warning);
        }
    }

    // ------------------------------------------------------------------ the open scene

    /// <summary>Whether the open scene has components of a package the project doesn't have.</summary>
    public bool IsUsedByScene(PackageInfo package) => _usedByScene.Contains(package);

    /// <summary>When another scene is open: finds the packages it needs and says so once.</summary>
    private void CheckScenePackages()
    {
        if (ReferenceEquals(_checkedScene, _state.ScenePath)) return;
        _checkedScene = _state.ScenePath;
        _usedByScene.Clear();
        foreach (var package in Packages.Catalog)
        {
            if (Packages.StateOf(package) != PackageState.NotAdded) continue;
            foreach (var assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                if (Packages.OwnerOf(assembly.GetName().Name) != package || PackageHost.FindInWorld(_app.World, assembly) is not { } type) continue;
                _usedByScene.Add(package);
                _log.Add($"{_checkedScene} uses {type.Name}, which is part of {package.Name}. This project doesn't have that package, so it does nothing: add it in the Packages panel.", OutputKind.Warning);
                _context?.SetStatus($"This scene needs {package.Name}: see Packages");
                break;
            }
        }
    }

    // ------------------------------------------------------------------ smoke (--smoke-packages)

    private double _packagesSmokeAt;
    private int _packagesSmokeStep;

    /// <summary>
    /// <c>--smoke-packages</c>, over three editor processes: adds 3D physics to a project without it, then changes its
    /// gravity, then checks the result. Each step goes through what the panel's buttons call. Leaves the project with the
    /// package, and writes <c>yeti-editor-package-needed.png</c>, <c>yeti-editor-packages.png</c> and
    /// <c>yeti-editor-package-settings.png</c>.
    /// </summary>
    private void SmokePackagesStep()
    {
        var t = _app.Time.RealElapsed;
        if (t < _packagesSmokeAt) return;
        _packagesSmokeAt = t + 0.7; // let each view draw before its screenshot
        var physics = Packages.Find("physics3d")!;
        var step = _packagesSmokeStep++;
        switch (_options.SmokePackages)
        {
            case 1 when step == 0:
                if (Packages.StateOf(physics) != PackageState.NotAdded) { SmokeDone(false, "the project already has 3D physics"); return; }
                var cube = _app.World.CreateEntity(new Name("Crate"), new Yeti.Transforms.Transform3D(new Vector3(2, 3, 0)));
                cube.Add(new Yeti.Physics3D.RigidBody3D());
                _state.Selected = cube;
                break;
            case 1 when step == 1:
                _window.Screenshot("yeti-editor-package-needed.png");
                break;
            case 1 when step == 2:
                if (NeedOf(typeof(Yeti.Physics3D.RigidBody3D).Assembly) is not { } need) { SmokeDone(false, "RigidBody3D doesn't ask for its package"); return; }
                _state.MarkSaved();
                need.Add();
                break;
            case 2 when step == 0:
                if (Packages.StateOf(physics) != PackageState.Added || !_app.HasPlugin<Yeti.Physics3D.Physics3DPlugin>()
                    || PackageHost.IsAddedInCode(_app, typeof(Yeti.Physics3D.Physics3DPlugin))) { SmokeDone(false, "3D physics wasn't added by the reload"); return; }
                _state.ShowPanel(PackagesPanel.WindowTitle);
                break;
            case 2 when step == 1:
                _window.Screenshot("yeti-editor-packages.png");
                break;
            case 2 when step == 2:
                _packagesPanel.Reveal(physics);
                break;
            case 2 when step == 3:
                _window.Screenshot("yeti-editor-package-settings.png");
                break;
            case 2 when step == 4:
                ((Yeti.Physics3D.Physics3DConfig)_packagesPanel.Form(physics, typeof(Yeti.Physics3D.Physics3DConfig))!.Value).Gravity = new Vector3(0, -5, 0);
                _state.MarkSaved();
                _packagesPanel.SaveSettings(physics);
                break;
            case 3 when step == 0:
                var gravity = _app.Resources.Get<Yeti.Physics3D.PhysicsWorld3D>().Gravity;
                if (gravity.Y != -5) SmokeDone(false, "the saved gravity wasn't used: " + gravity.ToString("0.##", CultureInfo.InvariantCulture));
                else SmokeDone(true, "3D physics was added and set up from the Packages panel, and runs with the saved gravity");
                break;
        }
    }
}
