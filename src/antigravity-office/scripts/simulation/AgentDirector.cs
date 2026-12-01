using System;
using System.Collections.Generic;
using Godot;

namespace AntigravityOffice;

public enum LeaseState
{
    ActiveTyping,
    WaitingInput
}

public sealed class AgentLease
{
    public required string LeaseKey { get; init; }
    public required string CharacterName { get; init; }
    public required string TargetRoom { get; set; }
    public required string TargetPoiKind { get; set; }
    public LeaseState State { get; set; } = LeaseState.ActiveTyping;
    public double GraceTimeRemainingSec { get; set; }
}

public sealed class AgentLeaseRegistry
{
    public const double GraceDurationSec = 12.0;

    private readonly Dictionary<string, AgentLease> _leases = new(StringComparer.Ordinal);
    private readonly Queue<string> _availableCharacters = new();
    private readonly HashSet<string> _leasedCharacters = new(StringComparer.Ordinal);

    public AgentLeaseRegistry(IEnumerable<string> roster)
    {
        foreach (string name in roster)
        {
            _availableCharacters.Enqueue(name);
        }
    }

    public IReadOnlyDictionary<string, AgentLease> Leases => _leases;
    public int AvailableCount => _availableCharacters.Count;

    public AgentLease? AcquireOrResumeMainLease(
        string conversationId,
        Func<string, string, bool> tryReserveRoom)
    {
        string key = NormalizeKey(conversationId);
        if (_leases.TryGetValue(key, out AgentLease? existing))
        {
            existing.State = LeaseState.ActiveTyping;
            existing.GraceTimeRemainingSec = 0.0;
            return existing;
        }

        if (_availableCharacters.Count == 0)
        {
            return null;
        }

        string character = DequeueAvailableCharacter();
        if (string.IsNullOrEmpty(character))
        {
            return null;
        }

        string targetRoom = "corporate_office";
        string poiKind = "DeskPOI";
        if (!tryReserveRoom(character, "corporate_office"))
        {
            targetRoom = "conference_room";
            poiKind = "ConferenceSeatPOI";
            if (!tryReserveRoom(character, targetRoom))
            {
                _availableCharacters.Enqueue(character);
                return null;
            }
        }

        var lease = new AgentLease
        {
            LeaseKey = key,
            CharacterName = character,
            TargetRoom = targetRoom,
            TargetPoiKind = poiKind,
            State = LeaseState.ActiveTyping
        };

        _leases[key] = lease;
        _leasedCharacters.Add(character);
        return lease;
    }

    public AgentLease? AcquireSubagentLease(
        string conversationId,
        string subagentId,
        Func<string, string, bool> tryReserveRoom)
    {
        string key = $"sub:{NormalizeKey(conversationId)}:{subagentId}";
        if (_leases.TryGetValue(key, out AgentLease? existing))
        {
            return existing;
        }

        if (_availableCharacters.Count == 0)
        {
            return null;
        }

        string character = DequeueAvailableCharacter();
        if (string.IsNullOrEmpty(character))
        {
            return null;
        }

        string targetRoom = "corporate_office";
        string poiKind = "DeskPOI";
        if (!tryReserveRoom(character, "corporate_office"))
        {
            targetRoom = "conference_room";
            poiKind = "ConferenceSeatPOI";
            if (!tryReserveRoom(character, targetRoom))
            {
                _availableCharacters.Enqueue(character);
                return null;
            }
        }

        var lease = new AgentLease
        {
            LeaseKey = key,
            CharacterName = character,
            TargetRoom = targetRoom,
            TargetPoiKind = poiKind,
            State = LeaseState.ActiveTyping
        };

        _leases[key] = lease;
        _leasedCharacters.Add(character);
        return lease;
    }

    public AgentLease? BeginGracePeriod(string conversationId)
    {
        string key = NormalizeKey(conversationId);
        if (!_leases.TryGetValue(key, out AgentLease? lease))
        {
            return null;
        }

        lease.State = LeaseState.WaitingInput;
        lease.GraceTimeRemainingSec = GraceDurationSec;
        return lease;
    }

    public AgentLease? ReleaseSubagentLease(string conversationId, string subagentId)
    {
        string key = $"sub:{NormalizeKey(conversationId)}:{subagentId}";
        return ReleaseLeaseByKey(key);
    }

    public IReadOnlyList<AgentLease> TickGraceTimers(double deltaSec)
    {
        var expired = new List<AgentLease>();
        foreach (AgentLease lease in _leases.Values)
        {
            if (lease.State != LeaseState.WaitingInput)
            {
                continue;
            }

            lease.GraceTimeRemainingSec -= deltaSec;
            if (lease.GraceTimeRemainingSec <= 0.0)
            {
                expired.Add(lease);
            }
        }

        foreach (AgentLease lease in expired)
        {
            ReleaseLeaseByKey(lease.LeaseKey);
        }

        return expired;
    }

    public AgentLease? ReleaseLeaseByKey(string key)
    {
        if (!_leases.Remove(key, out AgentLease? lease))
        {
            return null;
        }

        if (_leasedCharacters.Remove(lease.CharacterName))
        {
            _availableCharacters.Enqueue(lease.CharacterName);
        }

        return lease;
    }

    public IReadOnlyList<AgentLease> ReleaseAllLeases()
    {
        if (_leases.Count == 0)
        {
            return Array.Empty<AgentLease>();
        }

        var released = new List<AgentLease>(_leases.Values);
        _leases.Clear();
        _leasedCharacters.Clear();
        foreach (AgentLease lease in released)
        {
            _availableCharacters.Enqueue(lease.CharacterName);
        }

        return released;
    }

    private string DequeueAvailableCharacter()
    {
        while (_availableCharacters.Count > 0)
        {
            string candidate = _availableCharacters.Dequeue();
            if (!_leasedCharacters.Contains(candidate))
            {
                return candidate;
            }
        }

        return string.Empty;
    }

    private static string NormalizeKey(string conversationId)
    {
        return string.IsNullOrWhiteSpace(conversationId) ? "default" : conversationId;
    }
}

public sealed record PanicCandidate(
    string CharacterName,
    bool IsStanding,
    bool IsAutonomous,
    bool IsInView,
    bool IsPanicking
);

public partial class AgentDirector : Node
{
    private AgyBridge? _agyBridge;
    private RoomManager? _roomManager;
    private Main? _main;
    private readonly Random _rng = new();
    private readonly Dictionary<string, CharacterAgent> _agents = new(StringComparer.Ordinal);
    private readonly AgentLeaseRegistry _registry = new(CharacterAgent.Roster);

    public override void _Ready()
    {
        _agyBridge = GetNodeOrNull<AgyBridge>("/root/AgyBridge");
        _roomManager = GetNodeOrNull<RoomManager>("/root/RoomManager");
        _main = GetParentOrNull<Main>();

        if (_agyBridge is not null)
        {
            _agyBridge.SessionInitialized += OnSessionInitialized;
            _agyBridge.AgentTextDelta += OnAgentTextDelta;
            _agyBridge.ToolStepUpdated += OnToolStepUpdated;
            _agyBridge.SubagentUpdated += OnSubagentUpdated;
            _agyBridge.TurnCompleted += OnTurnCompleted;
            _agyBridge.ProcessError += OnProcessError;
            _agyBridge.SessionReset += OnSessionReset;
        }
    }

    public override void _ExitTree()
    {
        if (_agyBridge is not null)
        {
            _agyBridge.SessionInitialized -= OnSessionInitialized;
            _agyBridge.AgentTextDelta -= OnAgentTextDelta;
            _agyBridge.ToolStepUpdated -= OnToolStepUpdated;
            _agyBridge.SubagentUpdated -= OnSubagentUpdated;
            _agyBridge.TurnCompleted -= OnTurnCompleted;
            _agyBridge.ProcessError -= OnProcessError;
            _agyBridge.SessionReset -= OnSessionReset;
        }
    }

    public void RegisterAgent(CharacterAgent agent)
    {
        _agents[agent.CharacterName] = agent;
    }

    public override void _Process(double delta)
    {
        IReadOnlyList<AgentLease> expired = _registry.TickGraceTimers(delta);
        foreach (AgentLease lease in expired)
        {
            if (_agents.TryGetValue(lease.CharacterName, out CharacterAgent? agent))
            {
                agent.ReturnToAutonomous();
            }
        }
    }

    private void OnSessionInitialized(string conversationId)
    {
        EnsureMainAgentActive(conversationId);
    }

    private void OnAgentTextDelta(string conversationId, string _textDelta)
    {
        EnsureMainAgentActive(conversationId);
    }

    private void OnToolStepUpdated(string conversationId, string _toolName, string state)
    {
        EnsureMainAgentActive(conversationId);
        if (IsErrorState(state))
        {
            TriggerPanicOnStandingCharacter();
        }
    }

    private void OnSubagentUpdated(string conversationId, string subagentId, string _name, string state)
    {
        if (string.IsNullOrWhiteSpace(subagentId))
        {
            subagentId = "subagent";
        }

        bool isError = IsErrorState(state);
        if (state.Equals("DONE", StringComparison.OrdinalIgnoreCase) ||
            state.Equals("COMPLETED", StringComparison.OrdinalIgnoreCase) ||
            state.Equals("FINISHED", StringComparison.OrdinalIgnoreCase) ||
            isError)
        {
            AgentLease? released = _registry.ReleaseSubagentLease(conversationId, subagentId);
            if (released is not null && _agents.TryGetValue(released.CharacterName, out CharacterAgent? agent))
            {
                agent.ReturnToAutonomous();
            }
            if (isError)
            {
                TriggerPanicOnStandingCharacter();
            }
            return;
        }

        AgentLease? lease = _registry.AcquireSubagentLease(conversationId, subagentId, TryReserveRoomForCharacter);
        if (lease is null || !_agents.TryGetValue(lease.CharacterName, out CharacterAgent? subAgent))
        {
            return;
        }

        string anim = lease.TargetRoom == "corporate_office" ? "seated_back_typing" : "seated_front";
        if (subAgent.Mode != AgentMode.Directed)
        {
            subAgent.AssignDirectedTask(lease.TargetRoom, lease.TargetPoiKind, anim);
        }
    }

    private void OnTurnCompleted(string conversationId, string status, string error, string _response)
    {
        AgentLease? lease = _registry.BeginGracePeriod(conversationId);
        if (lease is not null && _agents.TryGetValue(lease.CharacterName, out CharacterAgent? agent))
        {
            agent.SetDirectedPose("seated_back");
        }

        if (IsErrorTurnResult(status, error))
        {
            TriggerPanicOnStandingCharacter();
        }
    }

    private void OnProcessError(string _message)
    {
        TriggerPanicOnStandingCharacter();
    }

    public static bool IsErrorTurnResult(string? status, string? error)
    {
        return IsErrorState(status) ||
               !string.IsNullOrWhiteSpace(error);
    }

    public static bool IsErrorState(string? state)
    {
        return string.Equals(state, "ERROR", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(state, "FAILED", StringComparison.OrdinalIgnoreCase);
    }

    public static string? SelectPanicCharacter(IReadOnlyList<PanicCandidate> candidates, Random? rng = null)
    {
        if (candidates.Count == 0)
        {
            return null;
        }

        rng ??= Random.Shared;

        Func<PanicCandidate, bool>[] tiers =
        {
            c => c.IsStanding && c.IsAutonomous && c.IsInView && !c.IsPanicking,
            c => c.IsStanding && c.IsAutonomous && c.IsInView,
            c => c.IsStanding && c.IsAutonomous && !c.IsPanicking,
            c => c.IsStanding && c.IsAutonomous,
            c => c.IsStanding && c.IsInView && !c.IsPanicking,
            c => c.IsStanding && !c.IsPanicking,
            c => c.IsStanding,
        };

        var matches = new List<string>();
        foreach (Func<PanicCandidate, bool> predicate in tiers)
        {
            matches.Clear();
            for (int i = 0; i < candidates.Count; i++)
            {
                if (predicate(candidates[i]))
                {
                    matches.Add(candidates[i].CharacterName);
                }
            }

            if (matches.Count > 0)
            {
                return matches[rng.Next(matches.Count)];
            }
        }

        return null;
    }

    public CharacterAgent? TriggerPanicOnStandingCharacter()
    {
        if (_agents.Count == 0)
        {
            return null;
        }

        Rect2? visibleRect = _main?.GetVisibleWorldRect();
        string? activeRoomId = _main?.ActiveRoomId;

        var candidates = new List<PanicCandidate>(_agents.Count);
        foreach (CharacterAgent agent in _agents.Values)
        {
            bool isInView = visibleRect.HasValue
                ? visibleRect.Value.HasPoint(agent.GlobalPosition)
                : (!string.IsNullOrEmpty(activeRoomId) && agent.CurrentRoom == activeRoomId);

            candidates.Add(new PanicCandidate(
                agent.CharacterName,
                agent.IsStanding,
                agent.Mode == AgentMode.Autonomous,
                isInView,
                agent.IsPanicking));
        }

        string? selectedName = SelectPanicCharacter(candidates, _rng);
        if (selectedName is null || !_agents.TryGetValue(selectedName, out CharacterAgent? selectedAgent))
        {
            return null;
        }

        selectedAgent.TriggerPanic();
        return selectedAgent;
    }

    private void OnSessionReset()
    {
        IReadOnlyList<AgentLease> released = _registry.ReleaseAllLeases();
        foreach (AgentLease lease in released)
        {
            if (_agents.TryGetValue(lease.CharacterName, out CharacterAgent? agent))
            {
                agent.ReturnToAutonomous();
            }
        }
    }

    private void EnsureMainAgentActive(string conversationId)
    {
        bool wasAlreadyLeased = _registry.Leases.ContainsKey(string.IsNullOrWhiteSpace(conversationId) ? "default" : conversationId);
        AgentLease? lease = _registry.AcquireOrResumeMainLease(conversationId, TryReserveRoomForCharacter);
        if (lease is null || !_agents.TryGetValue(lease.CharacterName, out CharacterAgent? agent))
        {
            return;
        }

        if (wasAlreadyLeased)
        {
            agent.SetDirectedPose("seated_back_typing");
        }
        else
        {
            agent.AssignDirectedTask(lease.TargetRoom, lease.TargetPoiKind, "seated_back_typing");
        }
    }

    private bool TryReserveRoomForCharacter(string characterName, string targetRoom)
    {
        if (_roomManager is null || !_agents.TryGetValue(characterName, out CharacterAgent? agent))
        {
            return true;
        }

        return _roomManager.RequestDirectedMove(characterName, agent.CurrentRoom, targetRoom);
    }
}
