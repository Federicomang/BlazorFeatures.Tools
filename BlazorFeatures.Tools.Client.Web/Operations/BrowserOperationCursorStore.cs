using Microsoft.JSInterop;

namespace BlazorFeatures.Tools.Client.Operations;

internal sealed class BrowserOperationCursorStore(IJSRuntime jsRuntime) : IOperationCursorStore
{
    private static string Key(Guid operationId) => $"BlazorFeatures.Tools.Operations:{operationId:N}";

    public async ValueTask<long?> GetAsync(Guid operationId, CancellationToken cancellationToken = default)
    {
        var value = await jsRuntime.InvokeAsync<string?>("sessionStorage.getItem", cancellationToken, Key(operationId));
        return long.TryParse(value, out var cursor) ? cursor : null;
    }

    public ValueTask SetAsync(Guid operationId, long cursor, CancellationToken cancellationToken = default)
        => jsRuntime.InvokeVoidAsync("sessionStorage.setItem", cancellationToken, Key(operationId), cursor.ToString(System.Globalization.CultureInfo.InvariantCulture));

    public ValueTask RemoveAsync(Guid operationId, CancellationToken cancellationToken = default)
        => jsRuntime.InvokeVoidAsync("sessionStorage.removeItem", cancellationToken, Key(operationId));
}
