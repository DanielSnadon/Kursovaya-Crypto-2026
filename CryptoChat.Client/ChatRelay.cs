using System.Net;
using System.Net.Http.Headers;

internal sealed class ChatRelay(HttpClient http)
{
    public async Task<T?> RequestAsync<T>(HttpMethod method, string path, string? bearer,
        object? body, CancellationToken token) where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
    public int Status { get; } = status;
}
