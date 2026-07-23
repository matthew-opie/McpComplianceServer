using System.Collections.Concurrent;

namespace McpComplianceServer;

public sealed class McpSessionStore
{
    private readonly ConcurrentDictionary<string, McpSession> _sessions = new(StringComparer.Ordinal);

    public string CreateSession()
    {
        var sessionId = Guid.NewGuid().ToString("N");
        _sessions[sessionId] = new McpSession(sessionId, DateTimeOffset.UtcNow);
        return sessionId;
    }

    public bool TryGet(string sessionId, out McpSession? session) =>
        _sessions.TryGetValue(sessionId, out session);

    public void MarkInitialized(string sessionId)
    {
        if (_sessions.TryGetValue(sessionId, out var session))
        {
            session.Initialized = true;
        }
    }

    public void Remove(string sessionId) => _sessions.TryRemove(sessionId, out _);

    public sealed class McpSession(string sessionId, DateTimeOffset createdAt)
    {
        public string SessionId { get; } = sessionId;
        public DateTimeOffset CreatedAt { get; } = createdAt;
        public bool Initialized { get; set; }
    }
}
