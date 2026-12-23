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
    private readonly AIConfig? _config; // null: the project's

    /// <summary>Creates the plugin with the project's settings (<see cref="ProjectPackages"/>), else the defaults.</summary>
    public AIPlugin() : this(null) { }

    /// <summary>Creates the plugin.</summary>
    /// <param name="config">Settings; null for the project's, else the defaults.</param>
    /// <exception cref="ArgumentOutOfRangeException">A setting is out of its documented range.</exception>
    public AIPlugin(AIConfig? config)
    {
        _config = config?.Copy();
        _config?.Validate();
    }

    /// <inheritdoc />
    public void Build(App app)
    {
        if (app.Resources.Contains<AIAgents>()) throw new InvalidOperationException("AIPlugin was already added.");
        var config = ProjectPackages.Settings(app, _config, static () => new AIConfig());
        config.Validate();
        var registry = app.Resources.Insert(new BehaviourRegistry { MaxTreeDepth = config.MaxTreeDepth });
        var agents = app.Resources.Insert(new AIAgents(config, registry, app.Resources, app.World, app.CreateLogger<AIPlugin>()));
        var perception = config.AddPerception ? app.Resources.Insert(new AIPerception(app.World, agents, config.Perception)) : null;
        app.AddSystem(Phase.FixedUpdate, new AISystem(agents, perception), config.SystemOrder);
    }
}
