using System.Collections.Concurrent;

namespace Knowz.MCP.Services.Session;

/// <summary>
/// The set of app session ids with a handshake-era request in flight on this copy (approximate session
/// metrics only: concurrent requests on one id share an entry,
/// logged by <see cref="SessionCleanupBackgroundService"/>). It used to decide whether the middleware
/// stripped <c>Mcp-Session-Id</c>; the stateless SDK rejects that header outright, so the middleware now
/// always strips it (spec MCP_Protocol_2026_07_28 R3).
/// </summary>
public interface IActiveSessionTracker
{
    void Track(string sessionId);
    bool IsKnown(string sessionId);
    void Remove(string sessionId);
    int Count { get; }
}

public class ActiveSessionTracker : IActiveSessionTracker
{
    private readonly ConcurrentDictionary<string, byte> _sessions = new();

    public void Track(string sessionId) => _sessions.TryAdd(sessionId, 0);
    public bool IsKnown(string sessionId) => _sessions.ContainsKey(sessionId);
    public void Remove(string sessionId) => _sessions.TryRemove(sessionId, out _);
    public int Count => _sessions.Count;
}
