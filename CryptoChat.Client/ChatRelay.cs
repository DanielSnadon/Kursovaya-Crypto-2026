using System.Net;
using System.Net.Http.Headers;

internal sealed class ChatRelay(HttpClient http)
{
    public async Task<T?> RequestAsync<T>(HttpMethod method, string path, string? bearer,
        object? body, CancellationToken token) where T : class
    {
        using var request = new HttpRequestMessage(method, path);
        if (bearer is not null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        if (!response.IsSuccessStatusCode)
        {
            string reason = $"Сервер отклонил запрос ({(int)response.StatusCode}).";
            if (response.Content.Headers.ContentType?.MediaType == "application/json")
            {
                var error = await response.Content.ReadFromJsonAsync<RelayError>(cancellationToken: token);
                reason = error?.Error ?? reason;
            }
            throw new ClientError((int)response.StatusCode, reason);
        }

        if (response.StatusCode == HttpStatusCode.NoContent || typeof(T) == typeof(object)) return null;
        return await response.Content.ReadFromJsonAsync<T>(cancellationToken: token);
    }

    private sealed record RelayError(string Error);
}

internal sealed class ClientError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
