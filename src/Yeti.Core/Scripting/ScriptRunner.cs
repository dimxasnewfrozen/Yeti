using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Yeti.Assets;
using Yeti.Scenes;
using Yeti.Timing;

namespace Yeti.Scripting;

/// <summary>
/// Owns the live <see cref="Script"/> objects of every entity with a <see cref="Scripts"/> component and runs their
/// callbacks. A resource added by <see cref="ScriptsPlugin"/>; headless, so servers run scripts too.
/// </summary>
/// <remarks>
/// <para>
/// <b>Sync.</b> Once a frame, in <see cref="Phase.PreUpdate"/>, the runner creates scripts for new <see cref="Scripts"/>
/// components (resolving type names with <see cref="GameTypes.Resolve"/> and restoring saved fields), recreates them
/// when a component's <see cref="Scripts.Items"/> array was replaced, destroys those whose component or entity went
/// away, and starts new ones. Then <see cref="Phase.FixedUpdate"/> and <see cref="Phase.Update"/> call
/// <see cref="Script.OnFixedUpdate"/> and <see cref="Script.OnUpdate"/>. Order is deterministic: entities by id, then
/// each entity's scripts in order.
/// </para>
/// <para>
/// <b>Cost.</b> Opt-in by data: with no <see cref="Scripts"/> components the runner's systems return at once and
/// allocate nothing; in steady state calling scripts allocates nothing either. Scripts are per-entity virtual calls,
/// so prefer ECS systems for anything numerous.
/// </para>
/// <para>
/// <b>Editors.</b> Set <see cref="Running"/> false in edit mode: scripts are still created (so the inspector can show and
/// edit them through <see cref="GetScripts"/> and <see cref="SerializedType"/>), but no callbacks run. Call
/// <see cref="Flush()"/> before snapshotting the world for Play; scene saves flush automatically. To reload game code
/// from a collectible assembly: <see cref="ReloadAll"/>, then <see cref="GameTypes.Forget"/> the old assembly and unload
/// it; the next frame recreates every script from its saved data with the new types.
/// </para>
/// </remarks>
public sealed class ScriptRunner
{
    /// <summary>One entity's running scripts.</summary>
    private sealed class Entry
    {
        public Entity Entity;
        public ScriptData[]? Source; // the Items array the scripts were built from or flushed to
        public Script?[] Scripts = [];
        public long Seen;
    }

    private readonly App _app;
    private readonly ILogger _log;
    private readonly ScriptsConfig _config;
    private readonly Query<Scripts> _query;
    private readonly List<Entry> _entries = [];
    private readonly List<Entry> _pending = [];
    private readonly List<(Entity Entity, ScriptData[]? Items)> _added = []; // Sync's collected changes, reused
    private readonly List<(Entry Entry, ScriptData[]? Items)> _changed = [];
    private readonly Dictionary<Entity, Entry> _byEntity = new();
    private readonly HashSet<string> _warned = new(StringComparer.Ordinal);
    private long _frame;
    private bool _iterating;
    private SceneWriter? _writer;

    /// <summary>Creates the runner for <paramref name="app"/>'s world. <see cref="ScriptsPlugin"/> does this.</summary>
    public ScriptRunner(App app, ScriptsConfig? config = null, ILogger? log = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        _app = app;
        _config = config ?? new ScriptsConfig();
        _log = log ?? NullLogger.Instance;
        _query = app.World.Query<Scripts>();
        Running = _config.Running;
    }

    /// <summary>The app whose world the runner serves.</summary>
    public App App => _app;

    /// <summary>
    /// Whether callbacks run (default <see cref="ScriptsConfig.Running"/>, true). An editor sets it false in edit mode:
    /// scripts are still created, kept in sync and destroyed, but don't start, update or receive events.
    /// </summary>
    public bool Running { get; set; }

    /// <summary>The number of entities with scripts.</summary>
    public int EntityCount => _byEntity.Count;

    internal float CurrentDelta { get; private set; }

    internal Coroutines? Coroutines => _app.Resources.TryGet<Coroutines>(out var c) ? c : null;

    private AssetServer? Assets => _app.Resources.TryGet<AssetServer>(out var a) ? a : null;

    // ---------------------------------------------------------------- game API

    /// <summary>
    /// Attaches a new <typeparamref name="T"/> to <paramref name="entity"/> (adding <see cref="Scripts"/> if needed) and
    /// returns it, so code can set its fields. It starts at the next <see cref="Phase.PreUpdate"/>.
    /// </summary>
    /// <remarks>May add a component (a structural change): don't call it while iterating a query over the entity.</remarks>
    public T Add<T>(Entity entity) where T : Script, new() => (T)Add(entity, new T());

    /// <summary>Attaches <paramref name="script"/>, a new instance of any script type (e.g. one an editor created by reflection).</summary>
    /// <exception cref="ArgumentException">The entity isn't alive, or the script is already attached.</exception>
    public Script Add(Entity entity, Script script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (!entity.IsAlive) throw new ArgumentException("The entity is not alive.", nameof(entity));
        if (script.Runner != null) throw new ArgumentException("The script is already attached to an entity.", nameof(script));
        if (!entity.Has<Scripts>()) entity.Add(new Scripts { Items = [] });
        var items = entity.Get<Scripts>().Items ?? [];
        var entry = EntryFor(entity, items);
        var newItems = new ScriptData[items.Length + 1];
        items.CopyTo(newItems, 0);
        newItems[^1] = new ScriptData { Type = GameTypes.NameOf(script.GetType()) };
        Attach(script, entity);
        var scripts = new Script?[entry.Scripts.Length + 1];
        entry.Scripts.CopyTo(scripts, 0);
        scripts[^1] = script;
        entry.Scripts = scripts;
        entry.Source = newItems;
        entity.Get<Scripts>().Items = newItems;
        return script;
    }

    /// <summary>Detaches and destroys <paramref name="script"/> (calling <see cref="Script.OnDestroy"/> if it started). Returns false if it isn't attached here.</summary>
    public bool Remove(Script script)
    {
        ArgumentNullException.ThrowIfNull(script);
        if (!_byEntity.TryGetValue(script.Entity, out var entry)) return false;
        var index = Array.IndexOf(entry.Scripts, script);
        if (index < 0) return false;
        var items = entry.Source ?? [];
        entry.Scripts = entry.Scripts.Where((_, i) => i != index).ToArray();
        entry.Source = items.Where((_, i) => i != index).ToArray();
        if (entry.Entity.IsAlive && entry.Entity.Has<Scripts>()) entry.Entity.Get<Scripts>().Items = entry.Source;
        Destroy(script);
        return true;
    }

    /// <summary>The first script of type <typeparamref name="T"/> on <paramref name="entity"/>, or null.</summary>
    public T? Get<T>(Entity entity) where T : class
    {
        if (!_byEntity.TryGetValue(entity, out var entry)) return null;
        foreach (var s in entry.Scripts)
            if (s is T t) return t;
        return null;
    }

    /// <summary>
    /// The script objects of <paramref name="entity"/>, aligned with its <see cref="Scripts.Items"/>; an entry is null
    /// when its type couldn't be resolved (its data is kept as it was). Empty before the entity's first sync.
    /// </summary>
    public ReadOnlySpan<Script?> GetScripts(Entity entity) =>
        _byEntity.TryGetValue(entity, out var entry) ? entry.Scripts : ReadOnlySpan<Script?>.Empty;

    /// <summary>
    /// Calls <see cref="IScriptHandler{TEvent}.OnEvent"/> on the started, enabled scripts of <paramref name="target"/>
    /// that handle <typeparamref name="TEvent"/>. Returns how many did. Allocation-free; does nothing while
    /// <see cref="Running"/> is false. The extension point plugins (physics collisions and triggers) and games use.
    /// </summary>
    public int Raise<TEvent>(Entity target, in TEvent e)
    {
        if (!Running || !_byEntity.TryGetValue(target, out var entry)) return 0;
        return Dispatch(entry, in e);
    }

    /// <summary><see cref="Raise{TEvent}"/> to every entity's scripts, in the usual order. Returns how many handled it.</summary>
    public int Broadcast<TEvent>(in TEvent e)
    {
        if (!Running) return 0;
        var n = 0;
        var wasIterating = _iterating;
        _iterating = true;
        try
        {
            for (var i = 0; i < _entries.Count; i++)
                n += Dispatch(_entries[i], in e);
        }
        finally
        {
            _iterating = wasIterating;
        }
        return n;
    }

    private int Dispatch<TEvent>(Entry entry, in TEvent e)
    {
        var n = 0;
        var scripts = entry.Scripts;
        for (var j = 0; j < scripts.Length; j++)
        {
            if (scripts[j] is not IScriptHandler<TEvent> handler || scripts[j] is not { Enabled: true, IsStarted: true, IsDestroyed: false } script) continue;
            try
            {
                handler.OnEvent(in e);
                n++;
            }
            catch (Exception ex)
            {
                Fault(script, ex, nameof(IScriptHandler<TEvent>.OnEvent));
            }
        }
        return n;
    }

    // ---------------------------------------------------------------- data

    /// <summary>
    /// Writes every script's current field values (and enabled state) into its entity's <see cref="Scripts"/>
    /// component, so saving, snapshotting or reloading keeps them. Runs automatically before scene saves
    /// (<see cref="Scenes.Scenes.Saving"/>). Allocates; not for every frame.
    /// </summary>
    public void Flush()
    {
        foreach (var entry in _entries) Flush(entry);
        foreach (var entry in _pending) Flush(entry);
    }

    /// <summary><see cref="Flush()"/> for one entity.</summary>
    public void Flush(Entity entity)
    {
        if (_byEntity.TryGetValue(entity, out var entry)) Flush(entry);
    }

    /// <summary>
    /// Flushes every script's fields to its data, then destroys every script object (calling
    /// <see cref="Script.OnDestroy"/> on started ones). The next sync recreates them all from the data, resolving type
    /// names again, which is how an editor reloads game code: call this, <see cref="GameTypes.Forget"/> the old assembly,
    /// unload it, load the new one.
    /// </summary>
    public void ReloadAll()
    {
        Flush();
        foreach (var entry in _entries) DestroyAll(entry);
        foreach (var entry in _pending) DestroyAll(entry);
        _entries.Clear();
        _pending.Clear();
        _byEntity.Clear();
        _warned.Clear();
        _writer = null;
    }

    // ---------------------------------------------------------------- per frame

    /// <summary>
    /// Brings the script objects in line with the <see cref="Scripts"/> components and starts new scripts (see the
    /// remarks on <see cref="ScriptRunner"/>). <see cref="ScriptsPlugin"/> runs it in <see cref="Phase.PreUpdate"/>; call
    /// it yourself after building a world outside the frame (e.g. right after an editor restores a snapshot).
    /// </summary>
    public void Sync(float delta = 0)
    {
        if (_byEntity.Count == 0 && _query.Count == 0) return;
        _frame++;
        CurrentDelta = delta;
        MergePending();

        // Only collect inside the chunk loop: building and destroying scripts runs user code (constructors,
        // OnDestroy) that may change the world, which a Friflo chunk loop doesn't allow.
        _added.Clear();
        _changed.Clear();
        foreach (var chunk in _query.Chunks)
        {
            var data = chunk.Span1;
            var entities = chunk.Entities;
            for (var i = 0; i < data.Length; i++)
            {
                var entity = entities[i];
                var items = data[i].Items;
                if (!_byEntity.TryGetValue(entity, out var entry))
                {
                    _added.Add((entity, items));
                    continue;
                }
                if (!ReferenceEquals(entry.Source, items)) _changed.Add((entry, items));
                entry.Seen = _frame;
            }
        }

        // Entries created by user code from here on (EntryFor) wait in _pending, so nothing shifts _entries while the
        // backward removal loop walks it.
        var wasIterating = _iterating;
        _iterating = true;
        try
        {
            for (var i = _entries.Count - 1; i >= 0; i--)
            {
                if (i >= _entries.Count) continue;
                var entry = _entries[i];
                if (entry.Seen == _frame) continue;
                _entries.RemoveAt(i);
                if (_byEntity.TryGetValue(entry.Entity, out var mapped) && ReferenceEquals(mapped, entry)) _byEntity.Remove(entry.Entity);
                DestroyAll(entry);
            }

            foreach (var (entry, items) in _changed)
            {
                if (ReferenceEquals(entry.Source, items)) continue; // rebuilt meanwhile (EntryFor from user code)
                DestroyAll(entry);
                entry.Source = items;
                entry.Scripts = Build(entry.Entity, items);
            }

            foreach (var (entity, items) in _added)
            {
                if (!entity.IsAlive || _byEntity.ContainsKey(entity)) continue; // deleted, or created meanwhile
                var entry = new Entry { Entity = entity, Source = items, Seen = _frame };
                _byEntity[entity] = entry;
                entry.Scripts = Build(entity, items);
                _pending.Add(entry);
            }
        }
        finally
        {
            _iterating = wasIterating;
            _added.Clear();
            _changed.Clear();
        }
        if (!_iterating) MergePending();

        if (!Running) return;
        _iterating = true;
        try
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (!entry.Entity.IsAlive) continue;
                var scripts = entry.Scripts;
                for (var j = 0; j < scripts.Length; j++)
                {
                    if (scripts[j] is not { Enabled: true, IsStarted: false, IsDestroyed: false } script) continue;
                    script.IsStarted = true;
                    try { script.OnStart(); }
                    catch (Exception ex) { Fault(script, ex, nameof(Script.OnStart)); }
                }
            }
        }
        finally
        {
            _iterating = false;
        }
    }

    /// <summary>Calls <see cref="Script.OnUpdate"/>. <see cref="ScriptsPlugin"/> runs it in <see cref="Phase.Update"/>.</summary>
    public void Update(float delta)
    {
        if (!Running || _entries.Count == 0) return;
        CurrentDelta = delta;
        _iterating = true;
        try
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (!entry.Entity.IsAlive) continue;
                var scripts = entry.Scripts;
                for (var j = 0; j < scripts.Length; j++)
                {
                    if (scripts[j] is not { Enabled: true, IsStarted: true, IsDestroyed: false } script) continue;
                    try { script.OnUpdate(); }
                    catch (Exception ex) { Fault(script, ex, nameof(Script.OnUpdate)); }
                }
            }
        }
        finally
        {
            _iterating = false;
        }
    }

    /// <summary>Calls <see cref="Script.OnFixedUpdate"/>. <see cref="ScriptsPlugin"/> runs it in <see cref="Phase.FixedUpdate"/>.</summary>
    public void FixedUpdate(float delta)
    {
        if (!Running || _entries.Count == 0) return;
        CurrentDelta = delta;
        _iterating = true;
        try
        {
            for (var i = 0; i < _entries.Count; i++)
            {
                var entry = _entries[i];
                if (!entry.Entity.IsAlive) continue;
                var scripts = entry.Scripts;
                for (var j = 0; j < scripts.Length; j++)
                {
                    if (scripts[j] is not { Enabled: true, IsStarted: true, IsDestroyed: false } script) continue;
                    try { script.OnFixedUpdate(); }
                    catch (Exception ex) { Fault(script, ex, nameof(Script.OnFixedUpdate)); }
                }
            }
        }
        finally
        {
            _iterating = false;
        }
    }

    // ---------------------------------------------------------------- internals

    private Entry EntryFor(Entity entity, ScriptData[] items)
    {
        if (_byEntity.TryGetValue(entity, out var entry))
        {
            if (!ReferenceEquals(entry.Source, items))
            {
                DestroyAll(entry);
                entry.Source = items;
                entry.Scripts = Build(entity, items);
            }
            return entry;
        }
        entry = new Entry { Entity = entity, Source = items, Scripts = Build(entity, items), Seen = _frame };
        _byEntity[entity] = entry;
        if (_iterating) _pending.Add(entry);
        else Insert(entry);
        return entry;
    }

    private void MergePending()
    {
        foreach (var entry in _pending) Insert(entry);
        _pending.Clear();
    }

    /// <summary>Inserts keeping <see cref="_entries"/> sorted by entity id (stable for equal ids).</summary>
    private void Insert(Entry entry)
    {
        int lo = 0, hi = _entries.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (_entries[mid].Entity.Id <= entry.Entity.Id) lo = mid + 1;
            else hi = mid;
        }
        _entries.Insert(lo, entry);
    }

    private void Attach(Script script, Entity entity)
    {
        script.Runner = this;
        script.Entity = entity;
    }

    private Script?[] Build(Entity entity, ScriptData[]? items)
    {
        if (items == null || items.Length == 0) return [];
        var scripts = new Script?[items.Length];
        for (var i = 0; i < items.Length; i++)
            scripts[i] = Create(entity, in items[i]);
        return scripts;
    }

    private Script? Create(Entity entity, in ScriptData data)
    {
        var type = GameTypes.Resolve(data.Type);
        if (type == null || !typeof(Script).IsAssignableFrom(type) || type.IsAbstract)
        {
            if (_warned.Add(data.Type ?? ""))
                _log.LogWarning("Script type '{Type}' on entity {Entity} {Problem}; its data is kept unchanged", data.Type, entity.Id,
                    type == null ? "isn't a loaded type" : "isn't a concrete Script class");
            return null;
        }
        Script script;
        try
        {
            script = (Script)Activator.CreateInstance(type)!;
        }
        catch (Exception e) when (e is MissingMethodException or System.Reflection.TargetInvocationException or MemberAccessException)
        {
            _log.LogError(e, "Could not create script {Type} on entity {Entity}; its data is kept unchanged", type.FullName, entity.Id);
            return null;
        }
        Attach(script, entity);
        script.Enabled = !data.Disabled;
        Restore(script, data.Fields);
        return script;
    }

    /// <summary>Sets the script's fields from saved data; unknown names are kept to be written back unchanged.</summary>
    private void Restore(Script script, ScriptField[]? fields)
    {
        if (fields == null || fields.Length == 0) return;
        var info = SerializedType.For(script.GetType());
        List<ScriptField>? unknown = null;
        foreach (var f in fields)
        {
            var field = f.Name == null ? null : info.Find(f.Name);
            if (field == null)
            {
                (unknown ??= []).Add(f);
                if (_warned.Add($"{info.Name}.{f.Name}"))
                    _log.LogWarning("Script {Type} has no saved field '{Field}'; the value is kept in the data", info.Name, f.Name);
                continue;
            }
            try
            {
                if (field.IsEntity) field.SetValue(script, f.Entity);
                else if (field.IsEntityList)
                {
                    var list = f.Entities ?? [];
                    field.SetValue(script, field.FieldType.IsArray ? list.ToArray() : new List<Entity>(list));
                }
                else if (field.AssetType is { } assetType)
                {
                    if (string.IsNullOrEmpty(f.Asset)) continue;
                    if (Assets is not { } assets)
                    {
                        _log.LogWarning("Script {Type}.{Field}: no AssetServer to load {Asset}", info.Name, f.Name, f.Asset);
                        continue;
                    }
                    var id = assets.Load(assetType, f.Asset);
                    (script.AssetIds ??= []).Add(id);
                    field.SetValue(script, field.Meta.Value.Handle!.FromId(id));
                }
                else if (f.Value != null)
                {
                    using var doc = JsonDocument.Parse(f.Value);
                    var reader = new SceneReader(info.Name, _log, static (_, _) => { });
                    field.SetValue(script, reader.ReadStandaloneValue(field.Meta.Value, doc.RootElement, $"{info.Name}.{field.Name}"));
                }
            }
            catch (Exception e) when (e is InvalidDataException or JsonException or NotSupportedException or InvalidOperationException or ArgumentException)
            {
                _log.LogWarning("Script {Type}.{Field} on entity {Entity}: could not restore the saved value ({Reason}); it keeps its initial value",
                    info.Name, f.Name, script.Entity.Id, e.Message);
            }
        }
        script.Unknown = unknown?.ToArray();
    }

    private void Flush(Entry entry)
    {
        var entity = entry.Entity;
        if (!entity.IsAlive || !entity.Has<Scripts>()) return;
        ref var component = ref entity.Get<Scripts>();
        if (!ReferenceEquals(component.Items, entry.Source)) return; // replaced since the last sync: that data wins
        var items = entry.Source ?? [];
        var flushed = new ScriptData[items.Length];
        for (var i = 0; i < items.Length; i++)
        {
            var script = i < entry.Scripts.Length ? entry.Scripts[i] : null;
            flushed[i] = script == null || script.IsDestroyed
                ? items[i]
                : new ScriptData { Type = items[i].Type ?? GameTypes.NameOf(script.GetType()), Disabled = !script.Enabled, Fields = Capture(script) };
        }
        component.Items = flushed;
        entry.Source = flushed;
    }

    private ScriptField[]? Capture(Script script)
    {
        var info = SerializedType.For(script.GetType());
        var fields = new List<ScriptField>(info.Fields.Count + (script.Unknown?.Length ?? 0));
        var assets = Assets;
        foreach (var field in info.Fields)
        {
            var value = field.GetValue(script);
            var saved = new ScriptField { Name = field.Name };
            if (field.IsEntity) saved.Entity = (Entity)value!;
            else if (field.IsEntityList) saved.Entities = value switch { Entity[] a => (Entity[])a.Clone(), List<Entity> l => l.ToArray(), _ => null };
            else if (field.AssetType != null)
            {
                var id = field.Meta.Value.Handle!.GetId(value!);
                if (id > 0 && assets?.GetPath(id) is { } key) saved.Asset = SceneWriter.RelativeAssetPath(assets.Root, key);
            }
            else
            {
                try
                {
                    saved.Value = (_writer ??= new SceneWriter(assets!, _log)).ValueToJson(field.Meta.Value, value, $"{info.Name}.{field.Name}");
                }
                catch (Exception e) when (e is NotSupportedException or InvalidOperationException or ArgumentException)
                {
                    _log.LogWarning("Script {Type}.{Field}: could not save the value ({Reason})", info.Name, field.Name, e.Message);
                    continue;
                }
            }
            fields.Add(saved);
        }
        if (script.Unknown != null) fields.AddRange(script.Unknown);
        return fields.Count == 0 ? null : fields.ToArray();
    }

    private void DestroyAll(Entry entry)
    {
        foreach (var script in entry.Scripts)
            if (script != null) Destroy(script);
    }

    private void Destroy(Script script)
    {
        if (script.IsDestroyed) return;
        script.IsDestroyed = true;
        if (script.IsStarted)
        {
            try { script.OnDestroy(); }
            catch (Exception ex) { Fault(script, ex, nameof(Script.OnDestroy)); }
        }
        script.StopAllCoroutines();
        if (script.AssetIds is { } ids && Assets is { } assets)
        {
            foreach (var id in ids)
                if (assets.GetRefCount(id) > 0) assets.Release(id);
            ids.Clear();
        }
    }

    private void Fault(Script script, Exception e, string callback)
    {
        _log.LogError(e, "Script {Type} on entity {Entity} threw in {Callback}{Disabled}", script.GetType().Name, script.Entity.Id, callback,
            _config.DisableOnException ? "; it was disabled" : "");
        if (_config.DisableOnException) script.Enabled = false;
    }
}
