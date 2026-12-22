using System.Diagnostics.CodeAnalysis;
using Yeti.Assets;

namespace Yeti.Graphics;

/// <summary>
/// A handle to a material file (<c>.material.json</c>) that many objects share: set it as <see cref="Material.Shared"/>.
/// <c>default</c> is none. Load it with <see cref="Materials"/>; scenes save it as the file's path.
/// </summary>
public readonly record struct SharedMaterial : IAssetHandle<SharedMaterial>
{
    internal SharedMaterial(int id) => Id = id;

    /// <summary>The asset's <see cref="AssetServer"/> id: 1-based, 0 means none.</summary>
    public int Id { get; }

    /// <summary>True if the handle came from a load (the file may not be loaded yet).</summary>
    public bool IsValid => Id > 0;

    /// <inheritdoc />
    public int AssetId => Id;

    /// <inheritdoc />
    public static Type AssetType => typeof(DataAssetValue<Material>);

    /// <inheritdoc />
    public static SharedMaterial FromAssetId(int id) => new(id);
}

/// <summary>The fields of a <see cref="Material"/>: which of them an object sets itself (<see cref="Material.Overrides"/>).</summary>
[Flags]
[SuppressMessage("Naming", "CA1711:Identifiers should not have incorrect suffix", Justification = "Not a suffix: they are fields.")]
public enum MaterialFields
{
    /// <summary>None: everything comes from the shared material.</summary>
    None = 0,
    /// <summary><see cref="Material.Albedo"/>.</summary>
    Albedo = 1 << 0,
    /// <summary><see cref="Material.Texture"/>.</summary>
    Texture = 1 << 1,
    /// <summary><see cref="Material.Emissive"/>.</summary>
    Emissive = 1 << 2,
    /// <summary><see cref="Material.Unlit"/>.</summary>
    Unlit = 1 << 3,
    /// <summary><see cref="Material.Shader"/>.</summary>
    Shader = 1 << 4,
    /// <summary><see cref="Material.Uniforms"/>.</summary>
    Uniforms = 1 << 5,
    /// <summary><see cref="Material.AlphaCutoff"/>.</summary>
    AlphaCutoff = 1 << 6,
    /// <summary><see cref="Material.TwoSided"/>.</summary>
    TwoSided = 1 << 7,
    /// <summary><see cref="Material.Metallic"/>.</summary>
    Metallic = 1 << 8,
    /// <summary><see cref="Material.Roughness"/>.</summary>
    Roughness = 1 << 9,
    /// <summary><see cref="Material.NormalMap"/>.</summary>
    NormalMap = 1 << 10,
    /// <summary><see cref="Material.NormalScale"/>.</summary>
    NormalScale = 1 << 11,
    /// <summary><see cref="Material.MetallicRoughnessMap"/>.</summary>
    MetallicRoughnessMap = 1 << 12,
    /// <summary><see cref="Material.OcclusionMap"/>.</summary>
    OcclusionMap = 1 << 13,
    /// <summary><see cref="Material.OcclusionStrength"/>.</summary>
    OcclusionStrength = 1 << 14,
    /// <summary><see cref="Material.EmissiveMap"/>.</summary>
    EmissiveMap = 1 << 15,
    /// <summary><see cref="Material.EmissiveColor"/>.</summary>
    EmissiveColor = 1 << 16,
    /// <summary><see cref="Material.EmissiveIntensity"/>.</summary>
    EmissiveIntensity = 1 << 17,
    /// <summary><see cref="Material.Translucency"/>.</summary>
    Translucency = 1 << 18,
    /// <summary><see cref="Material.TranslucencyColor"/>.</summary>
    TranslucencyColor = 1 << 19,
    /// <summary><see cref="Material.Thickness"/>.</summary>
    Thickness = 1 << 20,
    /// <summary><see cref="Material.Wind"/>.</summary>
    Wind = 1 << 21,
}

/// <summary>Replaces one of a model's own materials on a <see cref="ModelRenderer"/> (<see cref="ModelRenderer.Materials"/>).</summary>
public struct MaterialSlot
{
    /// <summary>Which of the model file's materials, from 0 (<see cref="Models.MaterialCount"/>).</summary>
    [Range(0)]
    public int Index;

    /// <summary>What it draws with instead.</summary>
    public Material Material;

    /// <summary>Slot 0 with a white material.</summary>
    public MaterialSlot() => Material = new Material();

    /// <summary>Replaces material <paramref name="index"/> of the model with <paramref name="material"/>.</summary>
    public MaterialSlot(int index, Material material)
    {
        Index = index;
        Material = material;
    }

    /// <summary>The position of the slot for material <paramref name="material"/> in <paramref name="slots"/>, or -1.</summary>
    internal static int Find(MaterialSlot[]? slots, int material)
    {
        if (slots != null)
            for (var i = 0; i < slots.Length; i++)
                if (slots[i].Index == material) return i;
        return -1;
    }

    /// <summary>
    /// Whether two renderers' slots draw the same, so they can share an instanced draw: the same shared materials without
    /// values of their own, or the same array.
    /// </summary>
    internal static bool Same(MaterialSlot[]? a, MaterialSlot[]? b)
    {
        if (ReferenceEquals(a, b)) return true;
        var count = a?.Length ?? 0;
        if (count != (b?.Length ?? 0)) return false;
        for (var i = 0; i < count; i++)
        {
            ref readonly var x = ref a![i];
            ref readonly var y = ref b![i];
            if (x.Index != y.Index || !x.Material.Shared.IsValid || x.Material.Shared != y.Material.Shared
                || x.Material.Overrides != MaterialFields.None || y.Material.Overrides != MaterialFields.None) return false;
        }
        return true;
    }
}

/// <summary>
/// Material files that many objects share. A resource added by <see cref="Client.ClientPlugin"/>.
/// </summary>
/// <remarks>
/// <para>
/// <b>Files.</b> A material is a data asset (<see cref="DataAssets"/>) named <c>&lt;name&gt;.material.json</c>, holding every
/// field of a <see cref="Material"/>. It is reference counted and hot-reloaded: renderers read it each frame, so a change to
/// the file, or <see cref="Set"/>, shows on everything that uses it.
/// </para>
/// <code>
/// var bark = materials.Load("materials/bark.material.json");
/// entity.Add(new MeshRenderer(trunk, new Material(bark)));
/// // One object's own colour; the rest still follows the file:
/// entity.Add(new MeshRenderer(stump, new Material(bark) { Albedo = Color.Gray, Overrides = MaterialFields.Albedo }));
/// </code>
/// <para>
/// Works wherever a <see cref="Material"/> goes: mesh renderers, model renderers per material
/// (<see cref="ModelRenderer.Materials"/>), scatter and foliage prototypes, mesh particles and <see cref="MeshInstances"/>. A
/// terrain layer takes the textures and tint of one by path (<see cref="Terrains.TerrainLayer.Material"/>).
/// </para>
/// </remarks>
public sealed class Materials
{
    /// <summary>The ending of material files: <c>.material.json</c>.</summary>
    public const string Extension = ".material.json";

    private static readonly Material Fallback = new();
    private readonly AssetServer _assets;
    private readonly DataAssets _data;

    /// <summary>Creates the resource on the app's assets.</summary>
    /// <param name="assets">The asset server materials load through.</param>
    /// <param name="data">Reads and writes their files.</param>
    public Materials(AssetServer assets, DataAssets data)
    {
        ArgumentNullException.ThrowIfNull(assets);
        ArgumentNullException.ThrowIfNull(data);
        (_assets, _data) = (assets, data);
    }

    /// <summary>Loads the material file at <paramref name="path"/> now, with its textures and shader. Adds a reference.</summary>
    /// <exception cref="FileNotFoundException">The file does not exist.</exception>
    /// <exception cref="InvalidDataException">The file isn't a material; the message says where.</exception>
    public SharedMaterial Load(string path) => new(_assets.LoadNow<DataAssetValue<Material>>(path));

    /// <summary>Starts loading a material file in the background. Adds a reference. Until it is loaded, its users draw white.</summary>
    public SharedMaterial LoadAsync(string path) => new(_assets.Load<DataAssetValue<Material>>(path));

    /// <summary>Drops a reference added by a load.</summary>
    public void Release(SharedMaterial material) => _assets.Release(material.Id);

    /// <summary>The values of a material file, if it is loaded.</summary>
    public bool TryGet(SharedMaterial material, out Material values)
    {
        if (_assets.TryGet<DataAssetValue<Material>>(material.Id, out var asset))
        {
            values = asset.Value;
            return true;
        }
        values = default;
        return false;
    }

    /// <summary>Changes a loaded material for everything that uses it. Write it to its file with <see cref="Save"/>.</summary>
    /// <exception cref="ArgumentException">The handle is invalid or the material isn't loaded.</exception>
    public void Set(SharedMaterial material, in Material values)
    {
        if (!_assets.TryGet<DataAssetValue<Material>>(material.Id, out var asset))
            throw new ArgumentException($"Material {material.Id} is not loaded.", nameof(material));
        asset.Value = Plain(values);
    }

    /// <summary>Writes a loaded material back to its file.</summary>
    /// <exception cref="ArgumentException">The handle is invalid or the material isn't loaded.</exception>
    public void Save(SharedMaterial material) => _data.Save(material.Id);

    /// <summary>
    /// Writes <paramref name="values"/> to a new material file (overwriting an existing one) and loads it. Values that come from
    /// a shared material are written out. Adds a reference.
    /// </summary>
    /// <param name="path">Relative to <see cref="AssetServer.Root"/>; by convention it ends in <see cref="Extension"/>.</param>
    /// <param name="values">The material.</param>
    public SharedMaterial Create(string path, in Material values) => new(_data.Create(typeof(Material), path, Plain(Resolve(values))));

    /// <summary>What <paramref name="material"/> draws with: itself, or its shared material with its own overrides on top.</summary>
    public Material Resolve(in Material material)
    {
        Material scratch = default;
        return Resolve(material, ref scratch);
    }

    /// <summary>
    /// <see cref="Resolve(in Material)"/> without copying where nothing is overridden; <paramref name="scratch"/> holds the
    /// result otherwise. For renderers, per object and frame.
    /// </summary>
    internal ref readonly Material Resolve(in Material material, ref Material scratch)
    {
        if (!material.Shared.IsValid) return ref material;
        ref readonly var shared = ref Fallback;
        if (_assets.TryGet<DataAssetValue<Material>>(material.Shared.Id, out var asset)) shared = ref asset.Value;
        if (material.Overrides == MaterialFields.None) return ref shared;
        scratch = shared;
        Apply(material, material.Overrides, ref scratch);
        return ref scratch;
    }

    /// <summary><see cref="Resolve(in Material, ref Material)"/> for a renderer that may be without the resource (tests).</summary>
    internal static ref readonly Material Resolve(Materials? materials, in Material material, ref Material scratch)
    {
        if (materials == null) return ref material;
        return ref materials.Resolve(material, ref scratch);
    }

    /// <summary>
    /// The prototypes with their shared materials filled in: <paramref name="prototypes"/> itself when none uses one, else
    /// <paramref name="buffer"/>, reused each frame.
    /// </summary>
    internal ScatterPrototype[] Resolve(ScatterPrototype[] prototypes, ref ScatterPrototype[] buffer)
    {
        var any = false;
        foreach (ref readonly var p in prototypes.AsSpan()) any |= p.Material.Shared.IsValid;
        if (!any) return prototypes;
        if (buffer.Length != prototypes.Length) buffer = new ScatterPrototype[prototypes.Length];
        Material scratch = default;
        for (var i = 0; i < prototypes.Length; i++)
        {
            buffer[i] = prototypes[i];
            if (prototypes[i].Material.Shared.IsValid) buffer[i].Material = Resolve(prototypes[i].Material, ref scratch);
        }
        return buffer;
    }

    /// <summary>A material without a shared one behind it: files don't build on each other.</summary>
    private static Material Plain(Material values)
    {
        values.Shared = default;
        values.Overrides = MaterialFields.None;
        return values;
    }

    /// <summary>Copies the chosen fields.</summary>
    internal static void Apply(in Material from, MaterialFields fields, ref Material to)
    {
        if ((fields & MaterialFields.Albedo) != 0) to.Albedo = from.Albedo;
        if ((fields & MaterialFields.Texture) != 0) to.Texture = from.Texture;
        if ((fields & MaterialFields.Emissive) != 0) to.Emissive = from.Emissive;
        if ((fields & MaterialFields.Unlit) != 0) to.Unlit = from.Unlit;
        if ((fields & MaterialFields.Shader) != 0) to.Shader = from.Shader;
        if ((fields & MaterialFields.Uniforms) != 0) to.Uniforms = from.Uniforms;
        if ((fields & MaterialFields.AlphaCutoff) != 0) to.AlphaCutoff = from.AlphaCutoff;
        if ((fields & MaterialFields.TwoSided) != 0) to.TwoSided = from.TwoSided;
        if ((fields & MaterialFields.Metallic) != 0) to.Metallic = from.Metallic;
        if ((fields & MaterialFields.Roughness) != 0) to.Roughness = from.Roughness;
        if ((fields & MaterialFields.NormalMap) != 0) to.NormalMap = from.NormalMap;
        if ((fields & MaterialFields.NormalScale) != 0) to.NormalScale = from.NormalScale;
        if ((fields & MaterialFields.MetallicRoughnessMap) != 0) to.MetallicRoughnessMap = from.MetallicRoughnessMap;
        if ((fields & MaterialFields.OcclusionMap) != 0) to.OcclusionMap = from.OcclusionMap;
        if ((fields & MaterialFields.OcclusionStrength) != 0) to.OcclusionStrength = from.OcclusionStrength;
        if ((fields & MaterialFields.EmissiveMap) != 0) to.EmissiveMap = from.EmissiveMap;
        if ((fields & MaterialFields.EmissiveColor) != 0) to.EmissiveColor = from.EmissiveColor;
        if ((fields & MaterialFields.EmissiveIntensity) != 0) to.EmissiveIntensity = from.EmissiveIntensity;
        if ((fields & MaterialFields.Translucency) != 0) to.Translucency = from.Translucency;
        if ((fields & MaterialFields.TranslucencyColor) != 0) to.TranslucencyColor = from.TranslucencyColor;
        if ((fields & MaterialFields.Thickness) != 0) to.Thickness = from.Thickness;
        if ((fields & MaterialFields.Wind) != 0) to.Wind = from.Wind;
    }

    private static readonly Dictionary<string, MaterialFields> ByName =
        Enum.GetValues<MaterialFields>().ToDictionary(static f => f.ToString(), StringComparer.Ordinal);

    /// <summary>The flag of a <see cref="Material"/> field, or <see cref="MaterialFields.None"/> for the two that aren't values.</summary>
    internal static MaterialFields FieldOf(string name) => ByName.GetValueOrDefault(name);
}
