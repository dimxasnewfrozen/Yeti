using System.Numerics;
using System.Text;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Scripting;
using Yeti.Testing;
using Yeti.Tests.Assets;
using Yeti.Transforms;

namespace Yeti.Tests.Overrides;

public struct OvPart { public float Size; public string? Label; }

[SceneName("ov.lamp")]
public struct OvLamp : IComponent
{
    public float Power;
    public OvPart Shade;
    public int[]? Steps;
    public Entity Target;
    public SceneHandle Spawns;
}

[SceneName("ov.extra")]
public struct OvExtra : IComponent { public int N; }

[SceneName("ov.tag")]
public struct OvTag : ITag;

public sealed class OvScript : Script
{
    public float Speed = 2.5f;
    public Entity Goal;
}

/// <summary>Per-instance differences of linked scenes (<see cref="SceneOverrides"/>).</summary>
public class SceneOverrideTests
{
    /// <summary>Entity 1 holds 2 (a lamp aimed at 3) and 3.</summary>
    private static string Lamp(float power, string two = "Bulb", string extra = "") => $$"""
        { "version": 1, "entities": [
          { "id": 1, "components": { "Yeti.Name": { "Value": "Lamp" }, "Yeti.Transforms.Transform3D": { "Position": [0, 0, 0] } } },
          { "id": 2, "parent": 1, "components": { "Yeti.Name": { "Value": "{{two}}" }, "ov.lamp": { "Power": {{power}}, "Shade": { "Size": 1, "Label": "a" }, "Steps": [1, 2], "Target": 3 }{{extra}} } },
          { "id": 3, "parent": 1, "components": { "Yeti.Name": { "Value": "Post" }, "yeti.scripts": { "Items": [{ "Type": "{{typeof(OvScript).FullName}}", "Fields": [{ "Name": "Speed", "Value": 4.0 }] }] } }, "tags": ["ov.tag"] } ] }
        """;

    private const string Room = """
        { "version": 1, "entities": [
          { "id": 5, "components": { "Yeti.Name": { "Value": "Room" } } },
          { "id": 6, "parent": 5, "components": { "Yeti.Name": { "Value": "Nested" }, "yeti.scene-link": { "Scene": "lamp.prefab.json" }, "yeti.scene-overrides": { "Items": [ { "Target": "2", "Component": "ov.lamp", "Field": "Power", "Value": 10 } ] } } } ] }
        """;

    private static Entity Place(TestApp test, string path) =>
        test.Scenes.Spawn(test.Scenes.Load(path), test.World, default, SpawnOptions.Linked | SpawnOptions.Authored);

    private static void Rewrite(TestApp test, string path, string json)
    {
        if (File.Exists(Path.Combine(test.Assets.Root, path))) File.WriteAllText(Path.Combine(test.Assets.Root, path), json);
        else test.Files.Write(path, Encoding.UTF8.GetBytes(json), notify: false);
        test.Scenes.Load(path, fresh: true);
        test.Step();
    }

    /// <summary>An app over a folder on disk, for what writes files.</summary>
    private static TestApp OnDisk(TempDir dir, params (string Name, string Json)[] files)
    {
        foreach (var (name, json) in files) dir.Write(name, json);
        return TestApp.Create(new TestAppOptions { AssetDirectory = dir.Path });
    }

    private static string[] Keys(Entity root) =>
        root.TryGet<SceneOverrides>(out var o) ? (o.Items ?? []).Select(i => $"{i.Target}|{i.Script ?? i.Component}|{i.Field}|{i.Kind}|{i.Value}").ToArray() : [];

    [Fact]
    public void Changes_are_recorded_as_differences_and_survive_a_reload_of_the_prefab()
    {
        using var test = TestApp.Create();
        test.LoadScene("lamp.prefab.json", Lamp(1));
        var root = Place(test, "lamp.prefab.json");
        Assert.False(test.Scenes.CaptureOverrides(root));
        Assert.Empty(Keys(root));

        var bulb = test.Find("Bulb");
        bulb.Get<OvLamp>().Shade.Size = 3;
        bulb.Get<OvLamp>().Steps = [1, 2, 3];
        bulb.Add(new OvExtra { N = 7 });
        var post = test.Find("Post");
        post.RemoveTag<OvTag>();
        Assert.True(test.Scenes.CaptureOverrides(bulb)); // any of its entities names the instance
        Assert.Equal(["2|ov.extra||Add|{ \"N\": 7 }", "2|ov.lamp|Shade.Size|Set|3", "2|ov.lamp|Steps|Set|[1, 2, 3]", "3|ov.tag||Remove|"], Keys(root));

        // The prefab renames the entity and changes what isn't overridden: that arrives, the rest stays.
        Rewrite(test, "lamp.prefab.json", Lamp(5, two: "Renamed").Replace("\"Size\": 1", "\"Size\": 9", StringComparison.Ordinal));
        var renamed = test.Find("Renamed");
        var lamp = renamed.Get<OvLamp>();
        Assert.Equal(5, lamp.Power);
        Assert.Equal(3, lamp.Shade.Size);
        Assert.Equal([1, 2, 3], lamp.Steps!);
        Assert.Equal(test.Find("Post"), lamp.Target);
        Assert.Equal(7, renamed.Get<OvExtra>().N);
        Assert.False(test.Find("Post").HasTag<OvTag>());
        Assert.False(test.Scenes.CaptureOverrides(root)); // nothing new
    }

    [Fact]
    public void An_override_stays_when_the_prefab_catches_up_and_goes_when_the_value_is_set_back()
    {
        using var test = TestApp.Create();
        test.LoadScene("lamp.prefab.json", Lamp(1));
        var root = Place(test, "lamp.prefab.json");
        test.Find("Bulb").Get<OvLamp>().Power = 5;
        test.Scenes.CaptureOverrides(root);

        Rewrite(test, "lamp.prefab.json", Lamp(5));
        test.Scenes.CaptureOverrides(root);
        Assert.Equal(["2|ov.lamp|Power|Set|5"], Keys(root));
        Rewrite(test, "lamp.prefab.json", Lamp(8));
        Assert.Equal(5, test.Find("Bulb").Get<OvLamp>().Power);

        test.Find("Bulb").Get<OvLamp>().Power = 8;
        test.Scenes.CaptureOverrides(root);
        Assert.Empty(Keys(root));
    }

    [Fact]
    public void A_target_that_is_gone_is_kept_reported_and_works_again_when_it_returns()
    {
        using var test = TestApp.Create();
        test.LoadScene("lamp.prefab.json", Lamp(1));
        var root = Place(test, "lamp.prefab.json");
        test.Find("Bulb").Get<OvLamp>().Power = 5;
        test.Scenes.CaptureOverrides(root);

        Rewrite(test, "lamp.prefab.json", """{ "version": 1, "entities": [ { "id": 1, "components": { "Yeti.Name": { "Value": "Lamp" } } } ] }""");
        Assert.Equal(SceneOverrideState.MissingEntity, Assert.Single(test.Scenes.CheckOverrides(root)).State);
        test.Find("Lamp").Get<Name>().Value = "Mine";
        test.Scenes.CaptureOverrides(root);
        Assert.Equal(["1|Yeti.Name|Value|Set|\"Mine\"", "2|ov.lamp|Power|Set|5"], Keys(root));
        Assert.Contains("\"Field\": \"Power\"", test.SceneJson(SceneSaveOptions.Editor));

        Rewrite(test, "lamp.prefab.json", Lamp(1));
        Assert.Equal(5, test.Find("Bulb").Get<OvLamp>().Power);
        Assert.All(test.Scenes.CheckOverrides(root), c => Assert.Equal(SceneOverrideState.Applied, c.State));
    }

    [Fact]
    public void Saved_one_line_per_override_and_loaded_with_references_out_of_the_instance()
    {
        using var test = TestApp.Create();
        test.LoadScene("lamp.prefab.json", Lamp(1));
        var root = Place(test, "lamp.prefab.json");
        root.Add(new Name("Instance"));
        var outside = test.World.CreateEntity(new Name("Outside"), new Authored());
        test.Find("Bulb").Get<OvLamp>().Target = outside;
        test.Find("Bulb").Get<OvLamp>().Spawns = test.Scenes.Load("lamp.prefab.json");
        test.Scenes.CaptureOverrides(root);

        var saved = test.SaveScene("level.scene.json", SceneSaveOptions.Editor);
        Assert.Contains("""
                    "yeti.scene-overrides": { "Items": [
                      { "Target": "2", "Component": "ov.lamp", "Field": "Spawns", "Value": "lamp.prefab.json" },
                      { "Target": "2", "Component": "ov.lamp", "Field": "Target", "Value": "#0", "Entities": [2] }
                    ] }
            """.ReplaceLineEndings("\n"), saved.ReplaceLineEndings("\n"));

        root.DeleteTree();
        outside.DeleteTree();
        var roots = new Entity[2];
        var level = test.Scenes.Load("level.scene.json", fresh: true);
        test.Scenes.SpawnAll(level, test.World, roots, default, SpawnOptions.Authored);
        Assert.Equal(test.Find("Outside"), test.Find("Bulb").Get<OvLamp>().Target);
        Assert.True(test.Find("Bulb").Get<OvLamp>().Spawns.IsValid);
        Assert.Equal(saved, test.SceneJson(SceneSaveOptions.Editor)); // the same bytes again

        // Renaming the asset an override names rewrites it, in the same layout.
        using var dir = new TempDir();
        var file = dir.Write("level.scene.json", saved);
        var result = AssetReferences.Rewrite(dir.Path, "lamp.prefab.json", "props/lamp.prefab.json", [file]);
        Assert.Equal(2, result.References);
        Assert.Equal(saved.Replace("\"lamp.prefab.json\"", "\"props/lamp.prefab.json\"", StringComparison.Ordinal), File.ReadAllText(file));
    }

    [Fact]
    public void Scripts_are_overridden_field_by_field()
    {
        using var test = TestApp.Create();
        test.LoadScene("lamp.prefab.json", Lamp(1));
        var root = Place(test, "lamp.prefab.json");
        var runner = test.Resources.Get<ScriptRunner>();
        test.Step(2);
        runner.Flush(); // live scripts write every field; the file lists one of them
        Assert.False(test.Scenes.CaptureOverrides(root));

        runner.Get<OvScript>(test.Find("Post"))!.Speed = 9;
        runner.Add(test.Find("Bulb"), new OvScript { Goal = test.Find("Post") });
        test.Step();
        runner.Flush();
        test.Scenes.CaptureOverrides(root);
        var type = typeof(OvScript).FullName;
        Assert.Equal([$"2|{type}||Add|{{ \"Fields\": [{{ \"Name\": \"Speed\", \"Value\": 2.5 }}, {{ \"Name\": \"Goal\", \"Entity\": \"@3\" }}] }}", $"3|{type}|Speed|Set|{{ \"Value\": 9 }}"], Keys(root));

        Rewrite(test, "lamp.prefab.json", Lamp(2));
        test.Step(2);
        Assert.Equal(9, runner.Get<OvScript>(test.Find("Post"))!.Speed);
        Assert.Equal(test.Find("Post"), runner.Get<OvScript>(test.Find("Bulb"))!.Goal);

        test.Scenes.RevertOverrides(root);
        test.Step(2);
        Assert.Equal(4, runner.Get<OvScript>(test.Find("Post"))!.Speed);
        Assert.False(test.Find("Bulb").Has<Scripts>());
        Assert.Empty(Keys(root));
    }

    [Fact]
    public void Nested_prefabs_take_their_own_overrides_first_and_the_scenes_last()
    {
        using var dir = new TempDir();
        using var test = OnDisk(dir, ("lamp.prefab.json", Lamp(1)), ("room.prefab.json", Room));
        var root = Place(test, "room.prefab.json");
        Assert.Equal(10, test.Find("Bulb").Get<OvLamp>().Power);
        Assert.False(test.Scenes.CaptureOverrides(root));

        test.Find("Bulb").Get<OvLamp>().Shade.Size = 4;
        test.Find("Nested").Get<Name>().Value = "Mine";
        test.Scenes.CaptureOverrides(root);
        Assert.Equal(["6|Yeti.Name|Value|Set|\"Mine\"", "6/2|ov.lamp|Shade.Size|Set|4"], Keys(root));

        // Only the inner prefab reloads: both levels apply again.
        Rewrite(test, "lamp.prefab.json", Lamp(1, extra: ", \"ov.extra\": { \"N\": 1 }"));
        var bulb = test.Find("Bulb");
        Assert.Equal((10f, 4f, 1), (bulb.Get<OvLamp>().Power, bulb.Get<OvLamp>().Shade.Size, bulb.Get<OvExtra>().N));
        Assert.Equal("Mine", bulb.Parent.Parent.Get<Name>().Value);

        // Applying to the outer prefab gives its file an override on the nested instance.
        Assert.Equal(2, test.Scenes.ApplyOverridesToSource(root));
        Assert.Empty(Keys(root));
        Assert.Equal(4, test.Find("Bulb").Get<OvLamp>().Shade.Size);
        var file = File.ReadAllText(dir.File("room.prefab.json"));
        Assert.Contains("\"Field\": \"Shade.Size\", \"Value\": 4", file);
        Assert.Contains("\"Value\": \"Mine\"", file);

        // Unlinking the outer one leaves the inner instance linked and still different.
        test.Find("Bulb").Get<OvLamp>().Power = 20;
        test.Scenes.CaptureOverrides(root);
        test.Scenes.MakeLocal(root);
        Rewrite(test, "lamp.prefab.json", Lamp(2));
        Assert.Equal((20f, 4f), (test.Find("Bulb").Get<OvLamp>().Power, test.Find("Bulb").Get<OvLamp>().Shade.Size));
    }

    [Fact]
    public void Revert_and_apply_take_the_chosen_overrides()
    {
        using var dir = new TempDir();
        using var test = OnDisk(dir, ("lamp.prefab.json", Lamp(1)));
        var root = Place(test, "lamp.prefab.json");
        var other = Place(test, "lamp.prefab.json");
        Entity Bulb(Entity of) => of.Children[0].Children[0];
        Bulb(root).Get<OvLamp>().Power = 5;
        Bulb(root).Get<OvLamp>().Shade.Label = null;
        Bulb(root).Get<OvLamp>().Target = root; // outside the prefab: can't go into its file
        Bulb(root).Remove<Name>();
        test.Scenes.CaptureOverrides(root);
        Assert.Equal(4, Keys(root).Length);

        Assert.Equal(1, test.Scenes.RevertOverrides(root, o => o.Component == "Yeti.Name"));
        Assert.Equal("Bulb", Bulb(root).Get<Name>().Value);
        Assert.Equal(2, test.Scenes.ApplyOverridesToSource(root));
        Assert.Equal(["2|ov.lamp|Target|Set|\"#0\""], Keys(root));
        Assert.Equal((5f, (string?)null), (Bulb(other).Get<OvLamp>().Power, Bulb(other).Get<OvLamp>().Shade.Label));
        Assert.Equal(root, Bulb(root).Get<OvLamp>().Target);
        test.Step();
        Assert.Equal(1, test.Scenes.RevertOverrides(root));
        Assert.Equal(root.Children[0].Children[1], Bulb(root).Get<OvLamp>().Target);
    }

    [Fact]
    public void An_overridden_transform_starts_without_smearing_and_entities_come_in_the_same_order()
    {
        using var test = TestApp.Create();
        test.LoadScene("lamp.prefab.json", Lamp(1).Replace("\"Yeti.Name\": { \"Value\": \"Lamp\" }", "\"Yeti.Name\": { \"Value\": \"Lamp\" }, \"Yeti.Transforms.PreviousTransform3D\": {}", StringComparison.Ordinal));
        var level = test.LoadScene("level.scene.json", """
            { "version": 1, "entities": [ { "id": 1, "components": { "yeti.scene-link": { "Scene": "lamp.prefab.json" },
              "yeti.scene-overrides": { "Items": [ { "Target": "1", "Component": "Yeti.Transforms.Transform3D", "Field": "Position", "Value": [1, 2, 3] }, { "Target": "2", "Component": "not.loaded", "Field": "X", "Value": 1 } ] } } } ] }
            """);
        var root = test.Scenes.Spawn(level, test.World); // a game's spawn: nothing is authored
        var lamp = test.Find("Lamp");
        Assert.Equal(new Vector3(1, 2, 3), lamp.Get<Transform3D>().Position);
        Assert.Equal(new Vector3(1, 2, 3), lamp.Get<PreviousTransform3D>().Value.Position);
        Assert.Equal([lamp.Id, lamp.Id + 1, lamp.Id + 2], new[] { lamp, test.Find("Bulb"), test.Find("Post") }.Select(e => e.Id));
        Assert.Equal([SceneOverrideState.Applied, SceneOverrideState.UnknownType], test.Scenes.CheckOverrides(root).Select(c => c.State));
    }

    /// <summary>The code of the guide's "Change one instance of a prefab" (docs/guides/scenes-and-prefabs.md), with this file's lamp.</summary>
    [Fact]
    public void Guide_example()
    {
        using var test = TestApp.Create();
        test.LoadScene("lamp.prefab.json", Lamp(1));
        var instance = Place(test, "lamp.prefab.json");
        var (scenes, bulb, problems) = (test.Scenes, test.Find("Bulb"), new List<string>());

        bulb.Get<OvLamp>().Power = 4;
        scenes.CaptureOverrides(instance);
        foreach (var (change, state) in scenes.CheckOverrides(instance))
            if (state != SceneOverrideState.Applied) problems.Add($"{change}: {state}");
        Assert.Empty(problems);
        Assert.Equal(1, scenes.RevertOverrides(instance, o => o.Field == "Power"));
        Assert.Equal(1, bulb.Get<OvLamp>().Power);
    }
}
