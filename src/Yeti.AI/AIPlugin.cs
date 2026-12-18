using Microsoft.Extensions.Logging;

namespace Yeti.AI;

/// <summary>
/// Adds the AI runtime: the <see cref="AIAgents"/>, <see cref="BehaviourRegistry"/> and <see cref="AIPerception"/>
/// resources, and one system in <see cref="Phase.FixedUpdate"/> (at <see cref="AIConfig.SystemOrder"/>) that advances
/// the AI clock, updates perception and ticks every <see cref="BehaviourTreeRunner"/> and <see cref="UtilityBrainRunner"/>.
/// Headless and opt-in; runs on servers. Behaviours (actions, conditions, inputs) are the game's: register them on
/// <see cref="BehaviourRegistry"/>. Add the <c>Yeti.AI.Navigation</c> bridge for <see cref="MoveTo"/> on navmesh agents.
/// </summary>
/// <remarks>Needs <c>AssetsPlugin</c> (a default plugin) to load trees and brains.</remarks>
public sealed class AIPlugin : IPlugin
{
    private readonly AIConfig _config;

    /// <summary>Creates the plugin with default settings.</summary>
    public AIPlugin() : this(null) { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Settings; null for defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of its documented range.</exception>
    public AIPlugin(AIConfig? config)
    {
        _config = (config ?? new AIConfig()).Copy();
        _config.Validate();
    }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<AIAgents>()) throw new InvalidOperationException("AIPlugin was already added.");
        var registry = app.Resources.Insert(new BehaviourRegistry { MaxTreeDepth = _config.MaxTreeDepth });
        var agents = app.Resources.Insert(new AIAgents(_config, registry, app.Resources, app.World, app.CreateLogger<AIPlugin>()));
        var perception = _config.AddPerception ? app.Resources.Insert(new AIPerception(app.World, agents, _config.Perception)) : null;
        app.AddSystem(Phase.FixedUpdate, new AISystem(agents, perception), _config.SystemOrder);
    }
}
