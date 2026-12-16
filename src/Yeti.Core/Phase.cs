namespace Yeti;

/// <summary>
/// The stages of a frame, in execution order. Simulation phases run on every runner
/// (client and headless server); render phases only run when a renderer drives the app.
/// </summary>
public enum Phase
{
    /// <summary>Start of frame: event pumping, input snapshot, network receive.</summary>
    First,
    /// <summary>Before gameplay: apply input and network state.</summary>
    PreUpdate,
    /// <summary>Fixed-rate simulation (physics, authoritative gameplay). May run 0..N times per frame.</summary>
    FixedUpdate,
    /// <summary>Variable-rate gameplay.</summary>
    Update,
    /// <summary>After gameplay: transform propagation, network send, cleanup.</summary>
    PostUpdate,
    /// <summary>World rendering. Client only.</summary>
    Render,
    /// <summary>UI, HUD and debug overlays drawn on top of the world. Client only.</summary>
    RenderUI,
}
