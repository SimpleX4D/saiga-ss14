using System.Linq;
using System.Numerics;
using Content.Client.GameTicking.Managers;
using Content.Client.Pointing.Components;
using Content.Shared._Mono.Saiga;
using Content.Shared.CCVar;
using Content.Shared.Construction;
using Content.Shared.Input;
using Content.Shared.Movement.Components;
using Robust.Client.GameObjects;
using Robust.Client.Input;
using Robust.Shared.Configuration;
using Robust.Shared.Console;
using Robust.Shared.Input;
using Robust.Shared.Map;
using Robust.Shared.Maths;
using Robust.Shared.Player;
using Robust.Shared.Timing;

namespace Content.Client._Mono.SaigaAgent;

/// <summary>
///     Client-side AI agent that pilots the local player's character. Enabling sends one event to
///     the server brain, which then reacts (event-driven) whenever the character hears someone and
///     pushes back a decision. This client talks via the "say" command and walks by holding
///     movement keys ("incmd") toward a follow target.
///
///     Supports a queue of actions from the server: the agent executes them one by one.
///     Movement actions (follow, pickup, pull, goto) use steering; instant actions (drop, store,
///     throw, swap, build, stop) fire immediately.
///
///     IMPORTANT: input commands (incmd) are only issued from <see cref="FrameUpdate"/> — never
///     from network handlers — because those run inside the sim tick / prediction, and injecting
///     input there mutates the input queue mid-enumeration (crash).
/// </summary>
public sealed class SaigaAgentSystem : EntitySystem
{
    [Dependency] private readonly IConsoleHost _con = default!;
    [Dependency] private readonly ISharedPlayerManager _player = default!;
    [Dependency] private readonly SharedTransformSystem _xform = default!;
    [Dependency] private readonly IConfigurationManager _cfg = default!;
    [Dependency] private readonly ClientGameTicker _ticker = default!;
    [Dependency] private readonly IGameTiming _timing = default!;
    [Dependency] private readonly IInputManager _input = default!;
    [Dependency] private readonly InputSystem _inputSys = default!;

    private ISawmill _sawmill = default!;
    private TimeSpan _nextAutoStart;

    public bool Enabled { get; private set; }
    public string Goal { get; private set; } =
        "Веди себя как обычный член экипажа: отвечай, когда к тебе обращаются, и иди за тем, кто просит.";

    // Step queue: actions to execute sequentially.
    private readonly Queue<AgentStep> _stepQueue = new();
    private AgentStep? _currentStep;
    private TimeSpan _stepStartTime; // time when current step was applied (prevents instant-complete)

    // Steering (state only; actual key presses happen in FrameUpdate).
    private NetEntity? _pickupTarget;          // walk to an item, then grab it
    private NetEntity? _pullTarget;            // walk to an item, then start pulling it
    private MapCoordinates? _gotoTarget;       // walk to a fixed point (e.g. a pointed location)

    // Build a wall: after "построй стену", the next point sets the build tile.
    private bool _awaitBuildPoint;
    private EntityCoordinates? _buildCoords;
    private int _buildAck;
    private const float BuildRange = 1.4f;
    private const string GirderPrototype = "Girder";

    private const float StopRange = 1.8f;
    private const float PickupApproach = 1.0f;
    private const float PickupRange = 1.6f;
    private const float Deadzone = 0.5f;
    private const float PointDetectRange = 12f;
    private readonly HashSet<string> _heldKeys = new();
    private readonly HashSet<EntityUid> _seenArrows = new();

    // Local obstacle avoidance (slide along one axis when stuck).
    private TimeSpan _stuckCheck;
    private float _prevDist;
    private int _slideMode;

    public override void Initialize()
    {
        base.Initialize();
        _sawmill = Logger.GetSawmill("saiga.agent.client");
        _cfg.OnValueChanged(SaigaCVars.AgentGoal, v => Goal = v, true);
        SubscribeNetworkEvent<SaigaAgentDecisionResponseEvent>(OnDecision);
        _sawmill.Info("SaigaAgentSystem initialized");
    }

    /// <summary>Autostart for headless: once connected, join the round and enable the agent.</summary>
    public override void Update(float frameTime)
    {
        if (!_cfg.GetCVar(SaigaCVars.AgentAutoStart))
            return;
        if (_timing.CurTime < _nextAutoStart)
            return;
        _nextAutoStart = _timing.CurTime + TimeSpan.FromSeconds(3);

        if (_player.LocalSession == null)
            return;

        if (!Enabled)
        {
            _sawmill.Info("autostart: enabling agent");
            SetEnabled(true);
            return;
        }

        var inGame = _player.LocalEntity is { } self && !Deleted(self);
        if (!inGame)
            TryJoin();
    }

    public void SetEnabled(bool enabled)
    {
        _sawmill.Info($"set_enabled: {enabled}");
        Enabled = enabled;
        if (!enabled)
        {
            ClearMovement();
            _stepQueue.Clear();
            _currentStep = null;
        }
        RaiseNetworkEvent(new SaigaAgentEnableEvent(
            enabled,
            Goal,
            _cfg.GetCVar(SaigaCVars.AgentEndpoint)));

        if (enabled)
        {
            var inGame = _player.LocalEntity is { } self && !Deleted(self);
            if (!inGame)
                TryJoin();
        }
    }

    /// <summary>
    ///     Joins the round without UI (for headless): readies up in lobby, or late-joins as a
    ///     passenger if the round is already running.
    /// </summary>
    public string TryJoin()
    {
        if (_player.LocalEntity is { } ent && !Deleted(ent))
            return "уже в игре";

        if (!_ticker.IsGameStarted)
        {
            _sawmill.Info("try_join: readying up in lobby");
            _con.ExecuteCommand("toggleready true");
            return "готов в лобби — заспавнюсь при старте раунда";
        }

        if (_ticker.DisallowedLateJoin)
            return "поздний вход запрещён сервером";

        if (_ticker.StationNames.Count == 0)
            return "нет доступных станций";

        var station = _ticker.StationNames.Keys.First();
        _sawmill.Info($"try_join: late-joining as Passenger on {station}");
        _con.ExecuteCommand($"joingame Passenger {station}");
        return "захожу в раунд (Passenger)";
    }

    public void SetGoal(string goal)
    {
        _sawmill.Info($"set_goal: \"{goal}\"");
        Goal = goal;
        if (Enabled)
            RaiseNetworkEvent(new SaigaAgentEnableEvent(
                true,
                Goal,
                _cfg.GetCVar(SaigaCVars.AgentEndpoint)));
    }

    /// <summary>Runs between ticks — the only safe place to issue input (incmd / interactions).</summary>
    public override void FrameUpdate(float frameTime)
    {
        // 1. Instant actions (drop, swap, throw, store) — fire immediately.
        ExecutePending();

        // 2. Interaction at approach: if we're close enough, interact with the target.
        //    These must run BEFORE ProcessStepQueue, because IsStepComplete for pickup/pull
        //    checks whether the target field was cleared by TryReachInteract (meaning we already grabbed it).
        TryReachInteract(ref _pickupTarget, EngineKeyFunctions.Use);
        TryReachInteract(ref _pullTarget, ContentKeyFunctions.TryPullObject);

        // 3. Wall construction check.
        TryBuild();

        // 4. Pointing-arrow detection (go-to / build point).
        DetectPointingArrow();

        // 5. Process step queue: advance to next step if current is done.
        ProcessStepQueue();

        // 6. Apply movement keys for the current steering target.
        ApplyKeys(DesiredKeys());
    }

    /// <summary>
    ///     Processes the current step, or advances to the next when the current is done.
    /// </summary>
    private void ProcessStepQueue()
    {
        if (!Enabled || _player.LocalEntity is not { } self || Deleted(self))
            return;

        // If current step is null, try to dequeue the next one.
        if (_currentStep == null)
        {
            if (_stepQueue.Count == 0)
                return;
            _currentStep = _stepQueue.Dequeue();
            _stepStartTime = _timing.CurTime;
            _sawmill.Info($"step_apply: {_currentStep.Action} target={_currentStep.Target}");
            ApplyStep(_currentStep);
        }

        // Check if current step is complete.
        if (_currentStep != null && IsStepComplete(self, _currentStep))
        {
            var act = _currentStep.Action;
            var tgt = _currentStep.Target;
            _sawmill.Info($"step_complete: {act} target={tgt} queue_remaining={_stepQueue.Count}");
            _currentStep = null;
            ClearMovement();
        }
    }

    private void ApplyStep(AgentStep step)
    {
        var act = step.Action.ToLowerInvariant();
        _sawmill.Info($"apply_step: {act} target={step.Target}");

        switch (act)
        {
            case "follow":
                _pickupTarget = null;
                _pullTarget = null;
                _gotoTarget = null;
                _sawmill.Info($"apply_step_follow: target={step.Target}");
                break;
            case "pickup":
                _pickupTarget = step.Target;
                _pullTarget = null;
                _gotoTarget = null;
                _sawmill.Info($"apply_step_pickup: target={step.Target}");
                break;
            case "pull":
                _pullTarget = step.Target;
                _pickupTarget = null;
                _gotoTarget = null;
                _sawmill.Info($"apply_step_pull: target={step.Target}");
                break;
            case "store":
                _pending.Enqueue((EngineKeyFunctions.Use, step.Target, false));
                _sawmill.Info($"apply_step_store: target={step.Target}");
                break;
            case "throw":
                _pending.Enqueue((ContentKeyFunctions.ThrowItemInHand, step.Target, true));
                _sawmill.Info($"apply_step_throw: target={step.Target}");
                break;
            case "drop":
                _pending.Enqueue((ContentKeyFunctions.Drop, null, false));
                _sawmill.Info("apply_step_drop");
                break;
            case "swap":
                _pending.Enqueue((ContentKeyFunctions.SwapHands, null, false));
                _sawmill.Info("apply_step_swap");
                break;
            case "build":
                _awaitBuildPoint = true;
                _pickupTarget = null;
                _pullTarget = null;
                _gotoTarget = null;
                _sawmill.Info("apply_step_build: awaiting pointing arrow");
                break;
            case "stop":
                ClearMovement();
                _sawmill.Info("apply_step_stop");
                break;
            case "goto":
                _gotoTarget ??= GetMapCoords(step.Target);
                _pickupTarget = null;
                _pullTarget = null;
                _sawmill.Info($"apply_step_goto: target={step.Target}");
                break;
            default:
                _sawmill.Warning($"apply_step_unknown: {act}");
                break;
        }
    }

    /// <summary>
    ///     Returns true when the current step's goal has been reached and nothing is pending.
    ///     Guards against instant-complete: a step must live at least 100ms before it can complete.
    /// </summary>
    private bool IsStepComplete(EntityUid self, AgentStep step)
    {
        var action = step.Action.ToLowerInvariant();

        // Anti-instant-complete: wait at least 100ms after step start.
        var elapsed = _timing.CurTime - _stepStartTime;
        if (elapsed < TimeSpan.FromMilliseconds(100))
            return false;

        // Instant actions are "complete" as soon as they fire (they have no follow-up movement).
        if (action is "drop" or "store" or "throw" or "swap" or "build" or "stop" or "none")
        {
            _sawmill.Info($"step_check: {action} instant=true");
            return true;
        }

        // Pickup/pull: completed when TryReachInteract cleared the target (interaction fired).
        if (action == "pickup" && _pickupTarget == null)
        {
            _sawmill.Info("step_check: pickup target=null -> complete (interaction fired)");
            return true;
        }
        if (action == "pull" && _pullTarget == null)
        {
            _sawmill.Info("step_check: pull target=null -> complete (interaction fired)");
            return true;
        }

        // For "follow" without a target entity — it's follow-the-speaker, never ends until stopped.
        if (action == "follow" && step.Target == null)
        {
            _sawmill.Debug("step_check: follow target=null -> endless (follow speaker)");
            return false;
        }

        if (action == "goto" && _gotoTarget == null)
        {
            _sawmill.Info("step_check: goto target=null -> complete");
            return true;
        }

        // Movement actions: check if we're within range of the target.
        if (action == "follow" || action == "goto" || action == "pickup" || action == "pull")
        {
            // If target entity is gone, step is done (failed).
            if (step.Target != null && (!TryGetEntity(step.Target.Value, out var ent) || Deleted(ent)))
            {
                _sawmill.Warning($"step_check: {action} target={step.Target} entity_gone -> complete(fail)");
                return true;
            }

            var selfPos = _xform.GetMapCoordinates(self);
            MapCoordinates targetPos;
            if (action == "goto" && _gotoTarget != null)
            {
                targetPos = _gotoTarget.Value;
            }
            else if (step.Target != null && TryGetEntity(step.Target.Value, out var targetEnt))
            {
                targetPos = _xform.GetMapCoordinates(targetEnt.Value);
            }
            else
            {
                _sawmill.Debug($"step_check: {action} no_target_pos -> waiting");
                return false;
            }

            if (selfPos.MapId != targetPos.MapId)
            {
                _sawmill.Warning($"step_check: {action} different_map -> complete(fail)");
                return true;
            }

            var dist = (targetPos.Position - selfPos.Position).Length();
            var threshold = (action == "pickup" || action == "pull") ? PickupApproach : StopRange;
            var arrived = dist <= threshold;

            if (arrived)
                _sawmill.Info($"step_check: {action} dist={dist:F2} <= {threshold} -> arrived");
            else
                _sawmill.Debug($"step_check: {action} dist={dist:F2} > {threshold} -> moving");

            return arrived;
        }

        _sawmill.Warning($"step_check: unknown_action={action} -> complete(fail)");
        return false;
    }

    /// <summary>Clears all movement targets and releases keys.</summary>
    private void ClearMovement()
    {
        _pickupTarget = null;
        _pullTarget = null;
        _gotoTarget = null;
        _buildCoords = null;
        _awaitBuildPoint = false;
    }

    /// <summary>When at the build tile, raise the girder construction (server consumes held steel).</summary>
    private void TryBuild()
    {
        if (_buildCoords is not { } coords)
            return;

        if (_player.LocalEntity is not { } self || Deleted(self))
        {
            _buildCoords = null;
            return;
        }

        var selfPos = _xform.GetMapCoordinates(self);
        var buildPos = _xform.ToMapCoordinates(coords);
        if (selfPos.MapId != buildPos.MapId)
            return;

        if ((buildPos.Position - selfPos.Position).Length() > BuildRange)
            return;

        _sawmill.Info("build: raising girder construction");
        RaiseNetworkEvent(new TryStartStructureConstructionMessage(
            GetNetCoordinates(coords), GirderPrototype, Angle.Zero, unchecked(_buildAck++)));
        _buildCoords = null;
    }

    /// <summary>Walk-to-then-interact: once within reach of the target entity, fire the interaction.</summary>
    private void TryReachInteract(ref NetEntity? target, BoundKeyFunction func)
    {
        if (target is not { } net)
            return;

        if (_player.LocalEntity is not { } self || Deleted(self)
            || !TryGetEntity(net, out var ent) || Deleted(ent.Value))
        {
            _sawmill.Warning($"reach_interact: target={net} entity_gone -> clearing");
            target = null;
            return;
        }

        var selfPos = _xform.GetMapCoordinates(self);
        var entPos = _xform.GetMapCoordinates(ent.Value);
        if (selfPos.MapId != entPos.MapId)
            return;

        var dist = (entPos.Position - selfPos.Position).Length();
        if (dist > PickupRange)
            return;

        _sawmill.Info($"reach_interact: target={net} dist={dist:F2} <= {PickupRange} -> firing {func}");
        SendInput(func, Transform(ent.Value).Coordinates, ent.Value);
        target = null;
    }

    private readonly Queue<(BoundKeyFunction Func, NetEntity? Target, bool AtCoords)> _pending = new();

    /// <summary>Runs instant actions (drop, swap, throw, store) queued from the network handler.</summary>
    private void ExecutePending()
    {
        while (_pending.Count > 0)
        {
            var (func, target, atCoords) = _pending.Dequeue();
            if (_player.LocalEntity is not { } self || Deleted(self))
                continue;

            if (target is { } net)
            {
                if (!TryGetEntity(net, out var ent) || Deleted(ent.Value))
                {
                    _sawmill.Warning($"execute_pending: target={net} entity_gone -> skip");
                    continue;
                }
                _sawmill.Info($"execute_pending: {func} target={net}");
                SendInput(func, Transform(ent.Value).Coordinates, atCoords ? EntityUid.Invalid : ent.Value);
            }
            else
            {
                _sawmill.Info($"execute_pending: {func} (no target)");
                SendInput(func, Transform(self).Coordinates, EntityUid.Invalid);
            }
        }
    }

    /// <summary>Sends a bound-key input command (like a click/keypress).</summary>
    private void SendInput(BoundKeyFunction func, EntityCoordinates coords, EntityUid uid)
    {
        if (_player.LocalSession is not { } session)
            return;

        var funcId = _input.NetworkBindMap.KeyFunctionID(func);

        var down = new ClientFullInputCmdMessage(_timing.CurTick, _timing.TickFraction, funcId,
            coords, new ScreenCoordinates(0, 0, default), BoundKeyState.Down, uid);
        _inputSys.HandleInputCommand(session, func, down);

        var up = new ClientFullInputCmdMessage(_timing.CurTick, _timing.TickFraction, funcId,
            coords, new ScreenCoordinates(0, 0, default), BoundKeyState.Up, uid);
        _inputSys.HandleInputCommand(session, func, up);
    }

    /// <summary>Detects a fresh "point" arrow nearby and locks its location as a go-to target.</summary>
    private void DetectPointingArrow()
    {
        if (!Enabled || _player.LocalEntity is not { } self || Deleted(self))
            return;

        var selfPos = _xform.GetMapCoordinates(self);
        var current = new HashSet<EntityUid>();
        EntityUid? nearest = null;
        var nearestDist = float.MaxValue;
        var nearestPos = MapCoordinates.Nullspace;

        var query = EntityQueryEnumerator<PointingArrowComponent>();
        while (query.MoveNext(out var uid, out _))
        {
            current.Add(uid);
            if (_seenArrows.Contains(uid))
                continue;

            var pos = _xform.GetMapCoordinates(uid);
            if (pos.MapId != selfPos.MapId)
                continue;

            var dist = (pos.Position - selfPos.Position).Length();
            if (dist <= PointDetectRange && dist < nearestDist)
            {
                nearestDist = dist;
                nearest = uid;
                nearestPos = pos;
            }
        }

        _seenArrows.UnionWith(current);
        _seenArrows.IntersectWith(current);

        if (nearest == null)
            return;

        if (_awaitBuildPoint)
        {
            _sawmill.Info("pointing_arrow: build point set");
            _buildCoords = Transform(nearest.Value).Coordinates;
            _awaitBuildPoint = false;
        }
        else
        {
            _sawmill.Info("pointing_arrow: go-to point set");
            _gotoTarget = nearestPos;
        }
    }

    private void OnDecision(SaigaAgentDecisionResponseEvent ev)
    {
        if (!Enabled)
        {
            _sawmill.Warning("on_decision: agent disabled, ignoring");
            return;
        }

        // Speak.
        if (!string.IsNullOrWhiteSpace(ev.Say))
        {
            var text = Sanitize(ev.Say!);
            if (text.Length > 0)
            {
                _sawmill.Info($"on_decision: say=\"{text}\"");
                _con.ExecuteCommand($"say {text}");
            }
        }

        // Queue all steps from the server.
        if (ev.Steps.Count > 0)
        {
            _sawmill.Info($"on_decision: queueing {ev.Steps.Count} steps (clearing previous queue)");
            _stepQueue.Clear();
            _currentStep = null;
            ClearMovement();
            _pending.Clear();

            foreach (var step in ev.Steps)
            {
                _sawmill.Info($"  step_queued: {step.Action} target={step.Target}");
                _stepQueue.Enqueue(step);
            }
        }
        else
        {
            _sawmill.Debug("on_decision: no steps, nothing to do");
        }
    }

    private HashSet<string> DesiredKeys()
    {
        var want = new HashSet<string>();

        if (!Enabled || _player.LocalEntity is not { } self || Deleted(self))
            return want;

        if (!TryResolveTargetPos(self, out var targetPos, out var arrival))
            return want;

        var selfPos = _xform.GetMapCoordinates(self);
        if (selfPos.MapId != targetPos.MapId)
            return want;

        var delta = targetPos.Position - selfPos.Position;
        var dist = delta.Length();
        if (dist <= arrival)
        {
            if (_currentStep?.Action?.ToLowerInvariant() is "goto")
                _gotoTarget = null;
            return want;
        }

        if (_cfg.GetCVar(CCVars.RelativeMovement) && TryComp<InputMoverComponent>(self, out var mover))
        {
            var parentRotation = mover.RelativeRotation;
            if (mover.RelativeEntity is { } rel && !Deleted(rel))
                parentRotation = _xform.GetWorldRotation(rel) + mover.RelativeRotation;

            delta = (-parentRotation).RotateVec(delta);
        }

        delta = Avoid(delta, dist);
        return KeysFromDelta(delta);
    }

    /// <summary>Local obstacle avoidance via axis-sliding.</summary>
    private Vector2 Avoid(Vector2 delta, float dist)
    {
        if (_timing.CurTime >= _stuckCheck)
        {
            _stuckCheck = _timing.CurTime + TimeSpan.FromSeconds(0.35);

            var progressed = _prevDist > 0f && _prevDist - dist > 0.08f;
            if (progressed)
                _slideMode = 0;
            else
                _slideMode = (_slideMode + 1) % 3;

            _prevDist = dist;
        }

        return _slideMode switch
        {
            1 => new Vector2(delta.X, 0f),
            2 => new Vector2(0f, delta.Y),
            _ => delta,
        };
    }

    private HashSet<string> KeysFromDelta(Vector2 delta)
    {
        var want = new HashSet<string>();
        if (delta.X > Deadzone) want.Add("MoveRight");
        else if (delta.X < -Deadzone) want.Add("MoveLeft");
        if (delta.Y > Deadzone) want.Add("MoveUp");
        else if (delta.Y < -Deadzone) want.Add("MoveDown");
        return want;
    }

    /// <summary>Resolves where to walk: pickup target > pointed point > follow target.</summary>
    private bool TryResolveTargetPos(EntityUid self, out MapCoordinates targetPos, out float arrival)
    {
        arrival = StopRange;

        if (_pickupTarget is { } pnet)
        {
            if (TryGetEntity(pnet, out var pent) && !Deleted(pent.Value))
            {
                targetPos = _xform.GetMapCoordinates(pent.Value);
                arrival = PickupApproach;
                return true;
            }
            _pickupTarget = null;
        }

        if (_pullTarget is { } qnet)
        {
            if (TryGetEntity(qnet, out var qent) && !Deleted(qent.Value))
            {
                targetPos = _xform.GetMapCoordinates(qent.Value);
                arrival = PickupApproach;
                return true;
            }
            _pullTarget = null;
        }

        if (_buildCoords is { } bcoords)
        {
            targetPos = _xform.ToMapCoordinates(bcoords);
            arrival = BuildRange;
            return true;
        }

        if (_gotoTarget is { } point)
        {
            targetPos = point;
            return true;
        }

        // Follow: walk toward the current step's target.
        if (_currentStep is { Target: { } net } && _currentStep.Action?.ToLowerInvariant() == "follow")
        {
            if (TryGetEntity(net, out var ent) && !Deleted(ent.Value))
            {
                targetPos = _xform.GetMapCoordinates(ent.Value);
                return true;
            }
        }

        targetPos = MapCoordinates.Nullspace;
        return false;
    }

    /// <summary>Gets MapCoordinates from a NetEntity.</summary>
    private MapCoordinates? GetMapCoords(NetEntity? net)
    {
        if (net == null)
            return null;
        if (!TryGetEntity(net.Value, out var ent) || Deleted(ent.Value))
            return null;
        return _xform.GetMapCoordinates(ent.Value);
    }

    private void ApplyKeys(HashSet<string> want)
    {
        foreach (var key in _heldKeys.ToArray())
        {
            if (!want.Contains(key))
            {
                _con.ExecuteCommand($"incmd {key} Up");
                _heldKeys.Remove(key);
            }
        }
        foreach (var key in want)
        {
            if (_heldKeys.Add(key))
                _con.ExecuteCommand($"incmd {key} Down");
        }
    }

    private static string Sanitize(string s)
    {
        return s.Replace("\r", " ").Replace("\n", " ").Replace("\"", "").Trim();
    }
}