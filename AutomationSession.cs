using System.Collections.Concurrent;
using FlaUI.Core;
using FlaUI.UIA2;

namespace WindowsAutomationMCP;

public sealed class AutomationSession : IDisposable
{
    public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
    public Application App { get; }
    public UIA2Automation Automation { get; }

    public AutomationSession(Application app, UIA2Automation automation)
    {
        App = app;
        Automation = automation;
    }

    public void Dispose()
    {
        try { App?.Dispose(); } catch { }
        try { Automation?.Dispose(); } catch { }
    }
}

public class AutomationSessionManager
{
    private readonly ConcurrentDictionary<string, AutomationSession> _sessions = new();

    public void Add(AutomationSession session) => _sessions[session.Id] = session;

    public AutomationSession Get(string id) =>
        _sessions.TryGetValue(id, out var s)
            ? s
            : throw new KeyNotFoundException($"Session '{id}' not found. Use launch_app first.");

    public IEnumerable<string> Ids => _sessions.Keys;

    public void Remove(string id)
    {
        if (_sessions.TryRemove(id, out var s))
            s.Dispose();
    }
}
