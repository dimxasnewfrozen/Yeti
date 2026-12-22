using System.Numerics;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Graphics;

namespace Yeti.Editor.Tests;

/// <summary>The editor's theme and what the panels build on it: contrast, icons per kind of object and file, number formats.</summary>
public class EditorThemeTests
{
    private struct Trophy : IComponent
    {
        public int Value;
    }

    [Fact]
    public void NormalTextHasAtLeast4Point5To1ContrastOnWhatItIsDrawnOn()
    {
        var t = EditorTheme.Graphite;
        (string Name, Vector4 Text, Vector4 On)[] pairs =
        [
            .. new[] { (nameof(t.Panel), t.Panel), (nameof(t.Field), t.Field), (nameof(t.Raised), t.Raised), (nameof(t.Back), t.Back) }
                .SelectMany(on => new[]
                {
                    ("Text on " + on.Item1, t.Text, on.Item2), ("Muted on " + on.Item1, t.Muted, on.Item2), ("Link on " + on.Item1, t.Link, on.Item2),
                    ("Error on " + on.Item1, t.Error, on.Item2), ("Warning on " + on.Item1, t.Warning, on.Item2),
                }),
            ("Text on Hover", t.Text, t.Hover),
            ("Text on Selection", t.Text, t.Selection),
            ("OnAccent on AccentFill", t.OnAccent, t.AccentFill),
            ("OnAccent on StopFill", t.OnAccent, t.StopFill),
            ("graph text on a node", ToVector(t.Graph.Text), ToVector(t.Graph.Node)),
            ("graph text on a blend tree", ToVector(t.Graph.Text), ToVector(t.Graph.TreeNode)),
            ("graph text on the running state", ToVector(t.Graph.Text), ToVector(t.Graph.Active)),
            ("graph text on Any State", ToVector(t.Graph.Text), ToVector(t.Graph.AnyState)),
            ("graph text on Entry", ToVector(t.Graph.Text), ToVector(t.Graph.Entry)),
            ("graph hint on the canvas", ToVector(t.Graph.Dim), ToVector(t.Graph.Back)),
        ];
        Assert.Empty(pairs.Where(p => EditorTheme.Contrast(p.Text, p.On) < 4.5f).Select(p => $"{p.Name}: {EditorTheme.Contrast(p.Text, p.On):0.00}"));

        // Icons and the bars that mark a selection need 3:1.
        Assert.True(EditorTheme.Contrast(t.Accent, t.Panel) >= 3f);
        Assert.True(EditorTheme.Contrast(t.Accent, t.Selection) >= 3f);
        // The measure itself: black on white is 21:1.
        Assert.Equal(21f, EditorTheme.Contrast(Vector4.One, Vector4.UnitW), 0.01f);

        static Vector4 ToVector(Color c) => new Vector4(c.R, c.G, c.B, c.A) / 255f;
    }

    [Fact]
    public void EveryTypeInTheIconTableExists()
    {
        // Referenced so their assemblies are here to look in.
        _ = (typeof(Physics2D.RigidBody2D), typeof(Physics3D.RigidBody3D), typeof(Navigation.NavAgent), typeof(PointLight), typeof(Net.NetId));
        foreach (var name in new[] { "Yeti.Core", "Yeti.Client", "Yeti.Physics2D", "Yeti.Physics3D", "Yeti.Navigation", "Yeti.Net" }) Assembly.Load(name);
        var assemblies = AppDomain.CurrentDomain.GetAssemblies();
        var missing = ObjectIcons.BuiltIn.Concat(ObjectIcons.SectionOnly).Select(row => row.Type)
            .Where(type => !type.StartsWith("Yeti.AI.", StringComparison.Ordinal)) // this project doesn't reference Yeti.AI
            .Where(type => assemblies.All(a => a.GetType(type) == null));
        Assert.Empty(missing);
    }

    [Fact]
    public void AnEntitysIconIsItsMostTellingKindAndExtensionsComeFirst()
    {
        var icons = new ObjectIcons();
        ComponentInfo transform = Info<Transforms.Transform3D>(), light = Info<PointLight>(), body = Info<Physics3D.RigidBody3D>(),
            emitter = Info<ParticleEmitter>(), trophy = Info<Trophy>();
        Assert.Equal(Icons.Entity, icons.ForEntity([transform], []));
        Assert.Equal(Icons.Physics, icons.ForEntity([transform, body], []));
        Assert.Equal(Icons.Light, icons.ForEntity([body, emitter, light, transform], [])); // whatever the order
        Assert.Equal(Icons.Transform, icons.ForComponent(typeof(Transforms.Transform3D)));
        Assert.Equal(Icons.Component, icons.ForComponent(typeof(Trophy)));

        var extensions = new EditorExtensions();
        var version = extensions.EntityIcons.Version;
        extensions.AddEntityIcon<Trophy>("");
        Assert.NotEqual(version, extensions.EntityIcons.Version); // the hierarchy drops its cached icons
        Assert.Equal("", extensions.EntityIcons.ForEntity([light, trophy], []));
        Assert.Equal("", extensions.EntityIcons.ForComponent(typeof(Trophy)));
        extensions.AddEntityIcon<PointLight>("");
        Assert.Equal("", extensions.EntityIcons.ForEntity([light, trophy], [])); // the last added wins
        Assert.Throws<ArgumentException>(() => extensions.AddEntityIcon<Trophy>("A"));
        Assert.Throws<ArgumentException>(() => extensions.AddEntityIcon<Trophy>(""));

        static ComponentInfo Info<T>() => ComponentInfo.For(typeof(T))!;
    }

    [Fact]
    public void EntityLabelsPickUpAnIconAddedLater()
    {
        var world = new World();
        var icons = new ObjectIcons();
        var labels = new EntityLabels(icons);
        var entity = world.CreateEntity(new Name("Cup"), new Trophy { Value = 1 });
        Assert.Equal(Icons.Entity, labels.Of(entity).Icon);
        icons.Add(typeof(Trophy), "");
        Assert.Equal("", labels.Of(entity).Icon);
    }

    [Theory]
    [InlineData(0f, "%.0f")]
    [InlineData(35f, "%.0f")]
    [InlineData(4.2f, "%.1f")]
    [InlineData(-0.25f, "%.2f")]
    [InlineData(0.125f, "%.3f")]
    [InlineData(34.99999f, "%.0f")] // a rotation back from its quaternion
    [InlineData(4294967295f, "%.0f")]
    [InlineData(float.NaN, "%.0f")]
    public void NumbersShowNoTrailingZeros(float value, string format) => Assert.Equal(format, Ui.NumberFormat(value));

    [Theory]
    [InlineData("campfire.prefab.json", "campfire", Icons.Prefab)]
    [InlineData("forest.scene.json", "forest", Icons.Scene)]
    [InlineData("robot.animgraph.data.json", "robot.animgraph", Icons.Data)]
    [InlineData("robot.anim.data.json", "robot.anim", Icons.Data)]
    [InlineData("grass.png", "grass", Icons.Image)]
    [InlineData("forest.terrain", "forest.terrain", Icons.Mountain)]
    [InlineData("LICENSE.txt", "LICENSE.txt", Icons.File)]
    [InlineData(".prefab.json", ".prefab.json", Icons.Prefab)]
    public void AssetTilesShowAShortNameAndAnIconPerKind(string file, string name, string icon)
    {
        Assert.Equal(name, AssetBrowser.ShortNameOf(file));
        Assert.Equal(icon, ObjectIcons.ForAsset(AssetBrowser.KindOf(file)));
    }

    [Fact]
    public void TheAssetViewIsRememberedAndOlderPreferenceFilesStillLoad()
    {
        using var temp = new TempDir();
        var path = temp["prefs.json"];
        File.WriteAllText(path, """{ "uiZoom": 1.5, "recent": { "components": ["A.B"] } }""");
        var prefs = EditorPreferences.Load(path, NullLogger.Instance);
        Assert.False(prefs.AssetList);
        prefs.AssetList = true;
        prefs.Save();
        var again = EditorPreferences.Load(path, NullLogger.Instance);
        Assert.True(again.AssetList);
        Assert.Equal(1.5f, again.UiZoom);
        Assert.Equal(["A.B"], again.Recent("components"));
    }
}
