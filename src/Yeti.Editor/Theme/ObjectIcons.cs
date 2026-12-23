namespace Yeti.Editor;

/// <summary>
/// The icon of an entity (from its components and tags) and of a component's section in the inspector: a table from type
/// to icon, most telling kind first. Extensions add to it with <see cref="EditorExtensions.AddEntityIcon{T}"/>; theirs win,
/// the last added first.
/// </summary>
/// <remarks>Types are listed by full name, since the editor doesn't reference the packages of most of them (physics, AI).</remarks>
internal sealed class ObjectIcons
{
    /// <summary>The built-in kinds. An entity gets the icon of the first row it has a component of.</summary>
    internal static readonly (string Type, string Icon)[] BuiltIn =
    [
        // What an entity is, before what it is made of.
        ("Yeti.AI.BehaviourTreeRunner", Icons.Person),
        ("Yeti.AI.UtilityBrainRunner", Icons.Person),
        ("Yeti.Physics3D.CharacterController3D", Icons.Person),
        ("Yeti.Physics2D.CharacterController2D", Icons.Person),
        ("Yeti.Graphics.DirectionalLight", Icons.Sun),
        ("Yeti.Graphics.PointLight", Icons.Light),
        ("Yeti.Graphics.SpotLight", Icons.Light),
        ("Yeti.Graphics.Camera3D", Icons.Camera),
        ("Yeti.Graphics.Camera2D", Icons.Camera),
        ("Yeti.Graphics.CameraRig", Icons.Camera),
        ("Yeti.Atmosphere.TimeOfDay", Icons.Clock),
        ("Yeti.Graphics.Sky", Icons.Cloud),
        ("Yeti.Graphics.FogVolume", Icons.Cloud),
        ("Yeti.Scenes.SceneSettings", Icons.Settings),
        ("Yeti.Graphics.SceneLook", Icons.Settings),
        ("Yeti.Terrains.Terrain", Icons.Mountain),
        ("Yeti.Graphics.ScatterRenderer", Icons.Tree),
        ("Yeti.Physics3D.ScatterColliders", Icons.Tree),
        ("Yeti.Tilemaps.TileMap2D", Icons.Grid),
        ("Yeti.Graphics.ParticleEmitter", Icons.Fire),
        ("Yeti.Graphics.Trail", Icons.Trail),
        ("Yeti.Graphics.PostProcess", Icons.Effect),
        ("Yeti.Graphics.ReflectionProbe", Icons.Mirror),
        ("Yeti.Graphics.Decal", Icons.Image),
        ("Yeti.UI.UiCanvas", Icons.Interface),
        ("Yeti.UI.UiText", Icons.Text),
        ("Yeti.UI.UiImage", Icons.Image),
        ("Yeti.UI.UiRect", Icons.Interface),
        ("Yeti.Graphics.Text2D", Icons.Text),
        ("Yeti.Graphics.Sprite", Icons.Image),
        ("Yeti.Graphics.SpriteAnimator", Icons.Animation),
        ("Yeti.Audio.AmbienceZone", Icons.Sound),
        ("Yeti.Audio.ReverbZone", Icons.Sound),
        ("Yeti.Audio.AudioListener", Icons.Ear),
        ("Yeti.Navigation.NavOffMeshLink", Icons.Route),
        ("Yeti.Navigation.NavObstacle", Icons.Route),
        ("Yeti.Navigation.NavAgent", Icons.Route),
        ("Yeti.Graphics.Animator", Icons.Animation),
        ("Yeti.Graphics.AnimationGraphPlayer", Icons.Animation),
        ("Yeti.Scenes.SceneLink", Icons.Prefab),
        ("Yeti.Graphics.ModelRenderer", Icons.Entity),
        ("Yeti.Graphics.MeshRenderer", Icons.Entity),
        ("Yeti.Audio.AudioSource", Icons.Sound),
        ("Yeti.Physics3D.Joint3D", Icons.Joint),
        ("Yeti.Physics2D.Joint2D", Icons.Joint),
        ("Yeti.Interaction.Interactable", Icons.Hand),
        ("Yeti.Combat.Hitbox", Icons.Combat),
        ("Yeti.Combat.Hurtbox", Icons.Combat),
        ("Yeti.Streaming.StreamingSource", Icons.Streaming),
        ("Yeti.Scripting.Scripts", Icons.Script),
        ("Yeti.Physics3D.RigidBody3D", Icons.Physics),
        ("Yeti.Physics2D.RigidBody2D", Icons.Physics),
        ("Yeti.Physics3D.Collider3D", Icons.Shape),
        ("Yeti.Physics2D.Collider2D", Icons.Shape),
    ];

    /// <summary>Icons of component sections only: every entity may have these, so they say nothing about it.</summary>
    internal static readonly (string Type, string Icon)[] SectionOnly =
    [
        ("Yeti.Transforms.Transform3D", Icons.Transform),
        ("Yeti.Transforms.Transform2D", Icons.Transform),
        ("Yeti.Transforms.WorldMatrix", Icons.Transform),
        ("Yeti.Transforms.RenderMatrix", Icons.Transform),
        ("Yeti.AI.Perception", Icons.Eye),
        ("Yeti.Animation.AnimationParameters", Icons.Settings),
        ("Yeti.Net.NetId", Icons.Network),
    ];

    private readonly Dictionary<string, (string Icon, int Rank)> _table = new(StringComparer.Ordinal);
    private int _nextRank = -1;

    public ObjectIcons()
    {
        for (var i = 0; i < BuiltIn.Length; i++) _table[BuiltIn[i].Type] = (BuiltIn[i].Icon, i);
        foreach (var (type, icon) in SectionOnly) _table[type] = (icon, int.MaxValue);
    }

    /// <summary>Goes up when the table changes (the hierarchy caches an entity's icon with its archetype).</summary>
    public int Version { get; private set; }

    /// <summary>Sets a type's icon, ahead of every icon set before.</summary>
    public void Add(Type type, string icon)
    {
        _table[type.FullName!] = (icon, _nextRank--);
        Version++;
    }

    /// <summary>The icon of an entity with these components and tags.</summary>
    public string ForEntity(ReadOnlySpan<ComponentInfo> components, ReadOnlySpan<ComponentInfo> tags)
    {
        var best = Icons.Entity;
        var rank = int.MaxValue;
        Look(components, ref best, ref rank);
        Look(tags, ref best, ref rank);
        return best;
    }

    private void Look(ReadOnlySpan<ComponentInfo> types, ref string best, ref int rank)
    {
        foreach (var info in types)
            if (_table.TryGetValue(info.Type.FullName!, out var row) && row.Rank < rank)
                (best, rank) = row;
    }

    /// <summary>The icon of a component's section.</summary>
    public string ForComponent(Type type) => _table.TryGetValue(type.FullName!, out var row) ? row.Icon : Icons.Component;

    /// <summary>The icon of a kind of file (<see cref="AssetBrowser.KindOf"/>).</summary>
    public static string ForAsset(string kind) => kind switch
    {
        "Scene" => Icons.Scene,
        "Prefab" => Icons.Prefab,
        "Data" => Icons.Data,
        "Material" => Icons.Material,
        "Input" => Icons.Gamepad,
        "Texture" => Icons.Image,
        "Map" or "Tileset" => Icons.Map,
        "Model" => Icons.Entity,
        "Audio" => Icons.Music,
        "Font" => Icons.Font,
        "Shader" or "JSON" => Icons.Code,
        "terrain" => Icons.Mountain,
        "navmesh" => Icons.Route,
        "scatter" => Icons.Tree,
        _ => Icons.File,
    };
}
