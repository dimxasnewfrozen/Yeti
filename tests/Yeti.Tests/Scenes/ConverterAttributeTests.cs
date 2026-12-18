using System.Collections.Concurrent;
using System.Text.Json;
using Yeti.Scenes;
using Yeti.Testing;

namespace Yeti.Tests.Authoring;

/// <summary>
/// A handle-like reference whose id is only meaningful in this process, saved by name (the pattern sprite clips
/// use): the id comes from a process-wide name table, so a name read back in another run maps to the same clip.
/// </summary>
[SceneValueConverter(typeof(M15ClipRefConverter))]
public readonly record struct M15ClipRef(int Id)
{
    private static readonly ConcurrentDictionary<string, int> Ids = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<int, string> Names = new();

    public static M15ClipRef Named(string name) => new(Ids.GetOrAdd(name, n =>
    {
        var id = Ids.Count + 1000;
        Names[id] = n;
        return id;
    }));

    public string? Name => Names.GetValueOrDefault(Id);
}

public sealed class M15ClipRefConverter : SceneValueConverter<M15ClipRef>
{
    public override void Write(Utf8JsonWriter writer, M15ClipRef value) => writer.WriteStringValue(value.Name);
    public override M15ClipRef Read(JsonElement json) =>
        json.GetString() is { Length: > 0 } name ? M15ClipRef.Named(name) : default;
}

[SceneName("m15.animator")]
public struct M15Animator : IComponent
{
    public M15ClipRef Clip;
    public M15ClipRef[]? Queue;
    public float Speed;
}

/// <summary>Names a converter that converts a different type.</summary>
[SceneValueConverter(typeof(M15ClipRefConverter))]
public struct M15WrongTarget { public int X; }

[SceneName("m15.wrong")]
public struct M15WrongHolder : IComponent { public M15WrongTarget Value; }

/// <summary>Names a type that is not a converter.</summary>
[SceneValueConverter(typeof(string))]
public struct M15NotAConverter { public int X; }

[SceneName("m15.notconverter")]
public struct M15NotAConverterHolder : IComponent { public M15NotAConverter Value; }

/// <summary><see cref="SceneValueConverterAttribute"/>: a type names its own converter (M15, sprite clips by name).</summary>
public class ConverterAttributeTests
{
    [Fact]
    public void An_attributed_type_saves_through_its_converter_without_registration()
    {
        Assert.False(SceneValueConverters.IsRegistered(typeof(M15ClipRef)));
        using var test = TestApp.Create();
        var run = M15ClipRef.Named("run");
        test.World.CreateEntity(new M15Animator { Clip = run, Queue = [M15ClipRef.Named("jump"), default], Speed = 2 });

        var json = test.SceneJson();
        Assert.Contains("\"run\"", json);
        Assert.Contains("\"jump\"", json);
        Assert.DoesNotContain(run.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), json);

        var spawned = test.Spawn(test.LoadScene("clip.scene.json", json));
        var animator = spawned.Get<M15Animator>();
        Assert.Equal(run, animator.Clip);
        Assert.Equal("jump", animator.Queue![0].Name);
        Assert.Equal(default, animator.Queue[1]);
        Assert.Equal(2f, animator.Speed);
    }

    [Fact]
    public void A_name_from_another_run_resolves_to_this_runs_id()
    {
        using var test = TestApp.Create();
        var spawned = test.SpawnScene(
            """{ "version": 1, "entities": [ { "id": 1, "components": { "m15.animator": { "Clip": "idle-from-file" } } } ] }""");
        Assert.Equal(M15ClipRef.Named("idle-from-file"), spawned.Get<M15Animator>().Clip);
    }

    [Fact]
    public void A_converter_for_another_type_is_refused_with_both_names()
    {
        using var test = TestApp.Create();
        test.World.CreateEntity(new M15WrongHolder());
        var e = Assert.Throws<InvalidOperationException>(() => test.SceneJson());
        Assert.Contains(nameof(M15WrongTarget), e.Message);
        Assert.Contains(nameof(M15ClipRef), e.Message);
    }

    [Fact]
    public void A_non_converter_type_is_refused()
    {
        using var test = TestApp.Create();
        test.World.CreateEntity(new M15NotAConverterHolder());
        var e = Assert.Throws<InvalidOperationException>(() => test.SceneJson());
        Assert.Contains(nameof(M15NotAConverter), e.Message);
    }
}
