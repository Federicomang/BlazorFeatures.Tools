using BlazorFeatures.Abstractions;
using Microsoft.AspNetCore.SignalR.Client;

namespace BlazorFeatures.Tools.Client.Events.Channels;

/// <summary>Connects an event channel to a BlazorFeatures hub from a .NET client.</summary>
public abstract class NativeSignalREventChannel<TChannel>(IEventDispatcher dispatcher)
    : IEventChannel<TChannel>, IEventChannelMembership, IAsyncDisposable
    where TChannel : class, IEventChannelContract
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<EventChannelScope, int> memberships = [];
    private HubConnection? connection;
    private IDisposable? receiver;
    private bool disposed;

    public abstract string Name { get; }

    /// <summary>Creates a connection owned by this channel with the host's URL, authentication, and reconnect policy.</summary>
    protected abstract HubConnection CreateConnection();

    public virtual ValueTask<EventAuthorizationResult> AuthorizeJoinAsync(
        EventAuthorizationContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(EventAuthorizationResult.Allow());

    public virtual ValueTask<EventAuthorizationResult> AuthorizePublishAsync(
        IEventRequest eventRequest,
        EventAuthorizationContext context,
        CancellationToken cancellationToken = default)
        => ValueTask.FromResult(EventAuthorizationResult.Allow());

    public async ValueTask<IAsyncDisposable> JoinAsync(
        EventChannelScope scope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(scope);
        await gate.WaitAsync(cancellationToken);
        try
        {
            var activeConnection = await GetConnectionAsync(cancellationToken);
            if (memberships.TryGetValue(scope, out var count))
            {
                memberships[scope] = count + 1;
            }
            else
            {
                await activeConnection.InvokeAsync(EventProtocol.JoinMethodName, scope, cancellationToken);
                memberships.Add(scope, 1);
            }
        }
        finally
        {
            gate.Release();
        }

        return new MembershipLease(() => LeaveAsync(scope));
    }

    public async ValueTask<EventDispatchResult> DispatchAsync(
        EventEnvelope envelope,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        HubConnection activeConnection;
        await gate.WaitAsync(cancellationToken);
        try
        {
            activeConnection = await GetConnectionAsync(cancellationToken);
        }
        finally
        {
            gate.Release();
        }

        var request = new EventPublishRequest
        {
            EventId = envelope.EventId,
            EventName = envelope.EventName,
            EventVersion = envelope.EventVersion,
            Scope = envelope.Scope,
            Payload = envelope.Payload,
            CorrelationId = envelope.CorrelationId
        };
        var response = await activeConnection.InvokeAsync<FeatureResponse<EventResponse>>(
            EventProtocol.PublishMethodName,
            request,
            cancellationToken);
        if (!response.Success)
            throw new EventManager.EventPublishRejectedException(response);

        return new EventDispatchResult(
            response.Data?.InProcessDeliveriesAccepted ?? 0,
            response.Data?.RemoteBroadcastAccepted ?? false,
            []);
    }

    // Called with the gate held. A connection started after its reconnect policy was
    // exhausted also needs to restore subscriptions.
    private async Task<HubConnection> GetConnectionAsync(CancellationToken cancellationToken)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (connection is null)
        {
            connection = CreateConnection();
            receiver = connection.On<EventEnvelope>(
                EventProtocol.ReceiveMethodName,
                envelope => dispatcher.DispatchAsync(typeof(TChannel), envelope).AsTask());
            connection.Reconnected += OnReconnectedAsync;
        }

        if (connection.State == HubConnectionState.Disconnected)
        {
            await connection.StartAsync(cancellationToken);
            await RestoreMembershipsAsync(connection, cancellationToken);
        }

        return connection;
    }

    private async Task OnReconnectedAsync(string? connectionId)
    {
        await gate.WaitAsync();
        try
        {
            if (!disposed && connection is { State: HubConnectionState.Connected } activeConnection)
                await RestoreMembershipsAsync(activeConnection, CancellationToken.None);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RestoreMembershipsAsync(HubConnection activeConnection, CancellationToken cancellationToken)
    {
        foreach (var scope in memberships.Keys)
            await activeConnection.InvokeAsync(EventProtocol.JoinMethodName, scope, cancellationToken);
    }

    private async ValueTask LeaveAsync(EventChannelScope scope)
    {
        await gate.WaitAsync();
        try
        {
            if (!memberships.TryGetValue(scope, out var count))
                return;
            if (count > 1)
            {
                memberships[scope] = count - 1;
                return;
            }

            memberships.Remove(scope);
            if (connection is { State: HubConnectionState.Connected } activeConnection)
                await activeConnection.InvokeAsync(EventProtocol.LeaveMethodName, scope);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        HubConnection? ownedConnection;
        await gate.WaitAsync();
        try
        {
            if (disposed)
                return;
            disposed = true;
            memberships.Clear();
            receiver?.Dispose();
            ownedConnection = connection;
            connection = null;
            if (ownedConnection is not null)
                ownedConnection.Reconnected -= OnReconnectedAsync;
        }
        finally
        {
            gate.Release();
        }

        if (ownedConnection is not null)
            await ownedConnection.DisposeAsync();
    }

    private sealed class MembershipLease(Func<ValueTask> release) : IAsyncDisposable
    {
        private Func<ValueTask>? releaseAction = release;

        public ValueTask DisposeAsync()
            => Interlocked.Exchange(ref releaseAction, null)?.Invoke() ?? ValueTask.CompletedTask;
    }
}
