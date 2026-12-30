namespace TelegramBot.Core.Models;

/// <summary>Состояние выбранных команд на экране деталей сессии /status.</summary>
public sealed class SessionCommandSelection
{
    private int? _sessionId;
    private string? _filter;
    private readonly HashSet<int> _commandIds = [];

    public IReadOnlySet<int> CommandIds => _commandIds;

    public bool MatchesScope(int sessionId, string filter) =>
        _sessionId == sessionId
        && string.Equals(_filter, filter, StringComparison.OrdinalIgnoreCase);

    public bool HasSelectionFor(int sessionId, string filter) =>
        MatchesScope(sessionId, filter) && _commandIds.Count > 0;

    public void SyncVisible(int sessionId, string filter, IEnumerable<int> selectableVisibleIds)
    {
        if (!MatchesScope(sessionId, filter))
        {
            SetScope(sessionId, filter);
            return;
        }

        _commandIds.IntersectWith(selectableVisibleIds);
    }

    public void Toggle(int sessionId, string filter, int commandId)
    {
        EnsureScope(sessionId, filter);
        if (!_commandIds.Add(commandId))
        {
            _commandIds.Remove(commandId);
        }
    }

    public void ToggleAll(int sessionId, string filter, IReadOnlyCollection<int> selectableIds)
    {
        EnsureScope(sessionId, filter);
        if (selectableIds.All(_commandIds.Contains))
        {
            _commandIds.Clear();
        }
        else
        {
            _commandIds.UnionWith(selectableIds);
        }
    }

    public int[] SnapshotIds(int sessionId, string filter) =>
        MatchesScope(sessionId, filter) ? _commandIds.ToArray() : [];

    public void Clear()
    {
        _sessionId = null;
        _filter = null;
        _commandIds.Clear();
    }

    private void EnsureScope(int sessionId, string filter)
    {
        if (!MatchesScope(sessionId, filter))
        {
            SetScope(sessionId, filter);
        }
    }

    private void SetScope(int sessionId, string filter)
    {
        _sessionId = sessionId;
        _filter = filter;
        _commandIds.Clear();
    }
}
