using Yeti.Assets;
using Yeti.Graphics;
using Yeti.Scenes;
using Yeti.Transforms;

namespace Yeti.Editor.Tests;

/// <summary>
/// M16: a camera's render-target asset and its saved <see cref="PostProcess.Effects"/> through undo/redo and Play/Stop
/// snapshots, which deep-copy the effect list (D-040), so later in-place edits never leak into history.
/// </summary>
public sealed class RenderFxEditorTests : IDisposable
{
    private readonly TempDir _dir = new();
    private App? _app;

    public void Dispose()
    {
        _app?.Resources.Get<AssetServer>().Dispose();
        _dir.Dispose();
    }

    private EditorState NewEditor(out App app)
    {
        app = _app = new App(new AppConfig { Assets = new AssetConfig { Root = _dir.Path, HotReload = false } });
        return new EditorState(app, new EditorConfig());
    }

    private static PostProcess WithEffect(Shader shader, float strength)
    {
        var effect = new PostEffect(shader);
        effect.Set("strength", strength);
        return new PostProcess { Effects = [effect] };
    }

    [Fact]
    public void Post_effects_and_target_assets_undo_redo_and_snapshot_by_value()
    {
        var state = NewEditor(out var app);
        var shader = Shader.FromAssetId(41);
        var target = RenderTarget.FromAssetId(42);
        var camera = app.World.CreateEntity(new Authored { Id = 1 }, new Transform3D(), new Camera3D(), new PostProcess());
        var post = ComponentInfo.For(typeof(PostProcess))!;
        var cam = ComponentInfo.For(typeof(Camera3D))!;

        state.Undo.Execute(new SetComponentCommand(camera, post, camera.Get<PostProcess>(), WithEffect(shader, 0.5f), null));
        state.Undo.Execute(new SetComponentCommand(camera, cam, camera.Get<Camera3D>(), new Camera3D { Target = target }, null));
        Assert.Equal(target, camera.Get<Camera3D>().Target);
        Assert.Equal(0.5f, camera.Get<PostProcess>().Effects![0].Uniforms[0].Value.X);

        // An in-place edit of the live array (as game code may do) doesn't reach the copies history and snapshots keep.
        var snapshot = WorldSnapshot.Capture([camera]);
        camera.Get<PostProcess>().Effects![0].Set("strength", 9f);

        Assert.True(state.Undo.Undo());
        Assert.False(camera.Get<Camera3D>().Target.IsValid);
        Assert.True(state.Undo.Undo());
        Assert.Null(camera.Get<PostProcess>().Effects);
        Assert.True(state.Undo.Redo());
        var redone = camera.Get<PostProcess>().Effects!;
        Assert.Equal((shader, true, 0.5f), (redone[0].Shader, redone[0].Enabled, redone[0].Uniforms[0].Value.X));

        camera.Delete();
        var restored = snapshot.Restore(app.World)[0];
        var effects = restored.Get<PostProcess>().Effects!;
        Assert.Equal(0.5f, effects[0].Uniforms[0].Value.X);
        Assert.Equal(target, restored.Get<Camera3D>().Target);
        effects[0].Set("strength", 3f);
        Assert.Equal(0.5f, snapshot.Restore(app.World)[0].Get<PostProcess>().Effects![0].Uniforms[0].Value.X); // each restore copies
    }

    [Fact]
    public void Adding_a_post_effect_in_the_inspector_makes_an_enabled_one()
    {
        var added = Assert.IsType<PostEffect>(FieldEditor.DefaultOf(typeof(PostEffect)));
        Assert.True(added.Enabled); // default(PostEffect) is off, which would add a dead effect
        Assert.False(added.Shader.IsValid);
        Assert.Equal(0f, Assert.IsType<float>(FieldEditor.DefaultOf(typeof(float)))); // other structs keep new T()
    }
}
