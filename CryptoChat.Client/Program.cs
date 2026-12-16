using CryptoChat;

var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = null);

var app = builder.Build();
var profile = app.Configuration["Chat:Profile"] ?? "default";
string dataFile = app.Configuration["Chat:DataFile"] ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CryptoChat", $"{Path.GetFileName(profile)}.db");

using var http = new HttpClient
{
    BaseAddress = new Uri(app.Configuration["Chat:ServerUrl"] ?? "http://127.0.0.1:6767"),
    Timeout = TimeSpan.FromSeconds(35)
};
var client = new ChatClient(new ChatRelay(http), new ClientStore(dataFile), app.Lifetime.ApplicationStopping);
app.Lifetime.ApplicationStarted.Register(() =>
    app.Logger.LogInformation("CryptoChat: потоковое хранение вложений включено."));

app.UseDefaultFiles();
app.UseStaticFiles();
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/local") && context.Request.Headers["X-Chat-Client"] != "1")
    {
        context.Response.StatusCode = 403;
        return;
    }
    context.Response.Headers.CacheControl = "no-store";
    try { await next(); }
    catch (ClientError error) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = error.Status;
        await context.Response.WriteAsJsonAsync(new { error = error.Message });
    }
    catch (OperationCanceledException) when (!context.Response.HasStarted)
    {
        if (!context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = 409;
            await context.Response.WriteAsJsonAsync(new { error = "Операция отменена или истекло ожидание сервера." });
        }
    }
    catch (Exception error) when (!context.Response.HasStarted &&
        error is HttpRequestException or FormatException or System.Text.Json.JsonException)
    {
        context.Response.StatusCode = 502;
        await context.Response.WriteAsJsonAsync(new { error = "Проверь состояние сервера и формат данных." });
    }
    catch (Exception error) when (!context.Response.HasStarted &&
        error is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
    {
        context.Response.StatusCode = 507;
        await context.Response.WriteAsJsonAsync(new { error = "Не удалось прочитать или сохранить данные. Проверь доступ к папке CryptoChat и свободное место." });
    }
});

var local = app.MapGroup("/local");
local.MapGet("/session", () => new
{
    login = client.Login,
    attachmentStorage = "disk",
    maxFileBytes = EncryptedFragment.MaxAttachmentBytes,
    maxTextCharacters = ChatClient.MaxTextCharacters
});
local.MapPost("/register", async (Credentials request, CancellationToken token) =>
{
    await client.RegisterAsync(request, token);
    return Results.NoContent();
});
local.MapPost("/login", (Credentials request, CancellationToken token) => client.SignInAsync(request, token));
local.MapPost("/logout", async () =>
{
    await client.SignOutAsync();
    return Results.NoContent();
});
local.MapGet("/contacts", (CancellationToken token) =>
    client.RequestAsync<ContactInfo[]>(HttpMethod.Get, "/contacts", null, token));
local.MapPost("/contacts", async (UserName request, CancellationToken token) =>
{
    await client.RequestAsync<object>(HttpMethod.Post, "/contacts", request, token);
    return Results.NoContent();
});
local.MapPut("/contacts/{peer}", async (string peer, ContactDecision request, CancellationToken token) =>
{
    await client.RequestAsync<object>(HttpMethod.Put, $"/contacts/{Uri.EscapeDataString(peer)}", request, token);
    return Results.NoContent();
});
local.MapDelete("/contacts/{peer}", async (string peer, CancellationToken token) =>
{
    await client.RequestAsync<object>(HttpMethod.Delete, $"/contacts/{Uri.EscapeDataString(peer)}", null, token);
    return Results.NoContent();
});

local.MapGet("/rooms", (CancellationToken token) =>
    client.RequestAsync<RoomInfo[]>(HttpMethod.Get, "/rooms", null, token));
local.MapPost("/rooms", (StartChat request, CancellationToken token) => client.OpenAsync(request, token));
local.MapPut("/rooms/{room:guid}/connection", (Guid room, CancellationToken token) =>
    client.JoinAsync(room, token));
local.MapDelete("/rooms/{room:guid}/connection", (Guid room, bool? both, CancellationToken token) =>
    client.RequestAsync<RoomInfo>(HttpMethod.Delete, $"/rooms/{room}/connection?both={(both == true ? "true" : "false")}", null, token));
local.MapDelete("/rooms/{room:guid}", async (Guid room, CancellationToken token) =>
{
    await client.RequestAsync<object>(HttpMethod.Delete, $"/rooms/{room}", null, token);
    return Results.NoContent();
});

local.MapPost("/rooms/{room:guid}/send", async (Guid room, HttpContext context) =>
{
    bool file = context.Request.Headers["X-Chat-Kind"] == "file" ||
        !string.IsNullOrEmpty(context.Request.Headers["X-Chat-Name"].ToString());
    string name = file ? Path.GetFileName(Uri.UnescapeDataString(context.Request.Headers["X-Chat-Name"].ToString()).Replace('\\', '/')) : "";
    if (file && string.IsNullOrEmpty(name)) name = "file";
    string mime = file ? context.Request.ContentType ?? "application/octet-stream" : "text/plain";
    int captionLength = 0;
    if (context.Request.Headers.TryGetValue("X-Chat-Caption-Length", out var header) &&
        (!file || !int.TryParse(header.ToString(), out captionLength) ||
         captionLength < 0 || captionLength > context.Request.ContentLength))
    {
        return Results.BadRequest(new { error = "Некорректная длина подписи к файлу." });
    }

    if (captionLength > ChatClient.MaxTextBytes)
        throw new ClientError(413, ChatClient.TextTooLong);
    if (file && context.Request.ContentLength - captionLength > EncryptedFragment.MaxAttachmentBytes)
        throw new ClientError(413, ChatClient.FileTooLarge);
    if (!file && context.Request.ContentLength > ChatClient.MaxTextBytes)
        throw new ClientError(413, ChatClient.TextTooLong);

    Guid transferId = Guid.TryParse(context.Request.Headers["X-Chat-Transfer"].ToString(), out var id)
        ? id : Guid.NewGuid();
    await client.SendAsync(room, file ? "file" : "text", name, mime,
        context.Request.BodyReader, captionLength, transferId, context.RequestAborted);
    return Results.NoContent();
});
local.MapPost("/rooms/{room:guid}/receive", (Guid room, CancellationToken token) =>
    client.ReceiveAsync(room, token));
local.MapPost("/send/cancel", (Guid? transfer) =>
{
    client.CancelSend(transfer);
    return Results.NoContent();
});
local.MapPost("/rooms/{room:guid}/receive/cancel", async (Guid room) =>
{
    await client.CancelReceiveAsync(room);
    return Results.NoContent();
});
local.MapPost("/rooms/{room:guid}/receive/pause", (Guid room) =>
{
    client.PauseReceive(room);
    return Results.NoContent();
});
local.MapPost("/rooms/{room:guid}/receive/resume", async (Guid room) =>
{
    await client.ResumeReceiveAsync(room);
    return Results.NoContent();
});
local.MapGet("/progress", (Guid? room) => new
{
    send = client.SendProgress,
    receive = client.ReceiveProgress,
    activeSend = client.ActiveSend,
    paused = room is Guid roomId && client.IsReceivePaused(roomId)
});

local.MapGet("/rooms/{room:guid}/history", (Guid room, CancellationToken token) =>
    client.HistoryAsync(room, token));
local.MapGet("/rooms/{room:guid}/history/{message:guid}", (Guid room, Guid message, bool outgoing) =>
    Download(room, message, outgoing, preview: false));
local.MapGet("/rooms/{room:guid}/history/{message:guid}/preview", (Guid room, Guid message, bool outgoing) =>
    Download(room, message, outgoing, preview: true));

app.MapGet("/download/{room:guid}/{message:guid}", (Guid room, Guid message, bool outgoing,
    bool? preview, HttpContext context) =>
{
    if (context.Request.Headers["Sec-Fetch-Site"] != "same-origin") return Results.StatusCode(403);
    return Download(room, message, outgoing, preview == true);
});

await app.RunAsync(app.Configuration["Chat:ListenUrl"] ?? "http://127.0.0.1:6770");

IResult Download(Guid room, Guid message, bool outgoing, bool preview)
{
    var file = client.Store.OpenAttachment(client.Login ?? throw new ClientError(401, "Сначала войди."), room, message, outgoing);
    if (file is null) return Results.NotFound();
    if (!preview)
        return Results.File(file.Content, "application/octet-stream", fileDownloadName: file.Name, enableRangeProcessing: true);

    string? imageType = ProbeImageType(file.Content);
    if (imageType is not null) return Results.File(file.Content, imageType, enableRangeProcessing: true);

    file.Content.Dispose();
    return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
}

static string? ProbeImageType(Stream stream)
{
    Span<byte> prefix = stackalloc byte[12];
    int bytesRead = stream.ReadAtLeast(prefix, prefix.Length, throwOnEndOfStream: false);
    stream.Position = 0;
    ReadOnlySpan<byte> header = prefix[..bytesRead];
    ReadOnlySpan<byte> png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
    ReadOnlySpan<byte> jpeg = [0xFF, 0xD8, 0xFF];
    if (header.StartsWith(png)) return "image/png";
    if (header.StartsWith(jpeg)) return "image/jpeg";
    if (header.StartsWith("GIF87a"u8) || header.StartsWith("GIF89a"u8)) return "image/gif";
    if (bytesRead >= 12 && header.StartsWith("RIFF"u8) && header[8..].SequenceEqual("WEBP"u8)) return "image/webp";
    if (header.StartsWith("BM"u8)) return "image/bmp";
    return null;
}
