using System.Collections.Generic;
using Robust.Shared.Serialization;

namespace Content.Shared._Mono.Saiga;

/// <summary>
///     Sent client -> server to turn the agent brain on/off for the sender's character and set
///     its goal. The server then reacts event-driven whenever the character hears someone.
/// </summary>
[Serializable, NetSerializable]
public sealed class SaigaAgentEnableEvent : EntityEventArgs
{
    public bool Enabled { get; }
    public string Goal { get; }

    /// <summary>The player's own endpoint (inference on their machine). Empty = server default.</summary>
    public string Endpoint { get; }

    public SaigaAgentEnableEvent(bool enabled, string goal, string endpoint)
    {
        Enabled = enabled;
        Goal = goal;
        Endpoint = endpoint;
    }
}

/// <summary>
///     One step in a sequence of agent actions. Sent server -> client.
/// </summary>
[Serializable, NetSerializable]
public sealed class AgentStep
{
    /// <summary>"follow" / "stop" / "pickup" / "drop" / "store" / "throw" / "swap" / "build" / "pull" / "goto".</summary>
    public string Action { get; }

    /// <summary>Who/what to act on. Null for actions that don't need a target.</summary>
    public NetEntity? Target { get; }

    public AgentStep(string action, NetEntity? target)
    {
        Action = action;
        Target = target;
    }
}

/// <summary>
///     Sent server -> client: a sequence of actions the agent should perform.
///     The client executes them one by one.
/// </summary>
[Serializable, NetSerializable]
public sealed class SaigaAgentDecisionResponseEvent : EntityEventArgs
{
    /// <summary>What to say out loud, or null/empty to stay silent.</summary>
    public string? Say { get; }

    /// <summary>Ordered list of actions to perform (max ~5).</summary>
    public List<AgentStep> Steps { get; }

    public SaigaAgentDecisionResponseEvent(string? say, List<AgentStep> steps)
    {
        Say = say;
        Steps = steps;
    }
}