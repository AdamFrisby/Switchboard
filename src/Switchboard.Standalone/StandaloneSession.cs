using System.Security.Cryptography;
using Microsoft.Data.Sqlite;

namespace Switchboard.Standalone;

/// <summary>
/// Trusted operator-only helper. Explicit registration stores only a verifier in the broker database.
/// It never reads environment credentials, writes a token file, configures Codex, starts a process,
/// adds a route, or grants model-callable administration. Dispose on startup failure or runtime exit.
/// </summary>
public sealed class StandaloneSession : IAsyncDisposable
{
    private readonly QueueStore _store;
    private string? _credential;
    private BrokerToolClient? _client;
    private ExactThreadBridge? _bridge;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _locallyClosed;
    private bool _revocationConfirmed;
    public bool IsLocallyClosed => Volatile.Read(ref _locallyClosed);
    public bool RevocationConfirmed => Volatile.Read(ref _revocationConfirmed);
    public string SessionId { get; }
    public TrustedLaunch Launch { get; }
    private StandaloneSession(QueueStore store, TrustedLaunch launch, string sessionId, string credential)
    { _store = store; Launch = launch; SessionId = sessionId; _credential = credential; }

    /// <summary>Invoke only after the operator approves this exact project/workspace and session lifetime.</summary>
    public static StandaloneSession Register(QueueStore store, TrustedLaunch launch, TimeSpan lifetime)
    {
        if (lifetime < TimeSpan.FromMinutes(1) || lifetime > TimeSpan.FromDays(1))
            throw new ArgumentOutOfRangeException(nameof(lifetime), "Session lifetime must be one minute to one day");
        var credential = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var id = "codex-" + Guid.NewGuid().ToString("N");
        store.RegisterSession(new(id, "codex-standalone", launch.Project, launch.Workspace,
            QueueStore.HashToken(credential), DateTimeOffset.UtcNow.Add(lifetime).ToUnixTimeSeconds()));
        return new(store, launch, id, credential);
    }

    /// <summary>Discover broker messaging tools. Call once, then bind a correlated host thread/start response.</summary>
    public async Task<ExactThreadBridge> ConnectAsync(Uri endpoint, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            if (_locallyClosed) throw new ObjectDisposedException(nameof(StandaloneSession));
            if (_client is not null) throw new BridgeException("binding_closed", "One bridge connection per registration; create a fresh approved session after failure or replacement");
            try
            {
                _client = new(endpoint, _credential!);
                var catalog = await ToolCatalog.DiscoverAsync(_client, cancellationToken);
                _bridge = new(Launch, _client, catalog);
                return _bridge;
            }
            catch
            {
                await CloseLocalAsync();
                ConfirmRevocation();
                throw;
            }
        }
        finally { _gate.Release(); }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync();
        try
        {
            await CloseLocalAsync();
            ConfirmRevocation();
        }
        finally { _gate.Release(); }
    }

    private async Task CloseLocalAsync()
    {
        if (_locallyClosed) return;
        _credential = null;
        // CloseAsync marks the dispatcher closed before its first await. Disposing HTTP also cancels
        // in-flight transport work, so database trouble cannot leave local callbacks active.
        var close = _bridge?.CloseAsync() ?? Task.CompletedTask;
        _client?.Dispose();
        await close;
        Volatile.Write(ref _locallyClosed, true);
    }

    private void ConfirmRevocation()
    {
        if (_revocationConfirmed) return;
        try
        {
            _store.Revoke(SessionId);
            Volatile.Write(ref _revocationConfirmed, true);
        }
        catch (Exception e) when (e is SqliteException or IOException or UnauthorizedAccessException or SwitchboardException)
        {
            // Clearing local secrets is not proof the registry accepted revocation. Keep that state
            // retryable, and tell the trusted operator instead of silently reporting disposal success.
            throw new BridgeException("revocation_unconfirmed", "Local dispatch is closed, but broker revocation was not confirmed. Retry disposal or revoke this session with the protected operator CLI.");
        }
    }
    public override string ToString() => $"Standalone session {SessionId} ({Launch.Project})";
}
