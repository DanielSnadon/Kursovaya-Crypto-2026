using System.Security.Claims;
using CryptoChat;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.Sqlite;
using ConnectionFactory = RabbitMQ.Client.ConnectionFactory;

const string scheme = "ChatBearer";
var builder = WebApplication.CreateBuilder(args);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.AddAuthentication(scheme).AddBearerToken(scheme);
builder.Services.AddAuthorization();

var app = builder.Build();
var hasher = new PasswordHasher<string>();
var factory = new ConnectionFactory
{
    Uri = new Uri(app.Configuration["RabbitMq:Uri"] ?? "amqp://chat_demo:chat_demo_local@127.0.0.1:5672/")
};
await using var connection = await factory.CreateConnectionAsync();
var broker = new ChatBroker(connection);
string dataFile = app.Configuration["Chat:ServerDataFile"] ??
    Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CryptoChat", "Server", "server.db");
using var state = new ChatState(dataFile);
app.Logger.LogInformation("CryptoChat: серверная база данных {Path}", Path.GetFullPath(dataFile));

app.Use(async (context, next) =>
{
    try { await next(); }
    catch (ChatError error) when (!context.Response.HasStarted)
    {
        context.Response.StatusCode = error.Status;
        await context.Response.WriteAsJsonAsync(new { error = error.Message });
    }
    catch (SqliteException error) when (!context.Response.HasStarted)
    {
        app.Logger.LogError(error, "Ошибка серверной базы данных.");
        context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        await context.Response.WriteAsJsonAsync(new { error = "Серверная база данных недоступна." });
    }
});
app.UseAuthentication();
app.UseAuthorization();

app.MapPost("/auth/register", (Credentials request) =>
{
    string? login = request.Login?.Trim();
    if (login is not { Length: > 0 and <= 64 } ||
        !login.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-') ||
        string.IsNullOrEmpty(request.Password))
        throw new ChatError(400, "Укажи пароль и логин до 64 символов. В логине допустимы буквы, цифры, точка, дефис и подчёркивание.");

    if (!state.Register(login, hasher.HashPassword(login, request.Password)))
        throw new ChatError(409, "Логин уже занят.");
    return Results.StatusCode(201);
});

app.MapPost("/auth/login", (Credentials request) =>
{
    var account = state.Account(request.Login?.Trim() ?? "");
    if (account is not { } found || string.IsNullOrEmpty(request.Password) ||
        hasher.VerifyHashedPassword(found.Login, found.Hash, request.Password) == PasswordVerificationResult.Failed)
        return Results.Unauthorized();

    var identity = new ClaimsIdentity([
        new Claim(ClaimTypes.NameIdentifier, found.Login),
        new Claim(ClaimTypes.Sid, found.Id)
    ], scheme);
    return Results.SignIn(new ClaimsPrincipal(identity), authenticationScheme: scheme);
});

var api = app.MapGroup("").RequireAuthorization();
api.AddEndpointFilter(async (context, next) =>
{
    var user = context.HttpContext.User;
    string? login = user.FindFirstValue(ClaimTypes.NameIdentifier);
    if (login is null || state.Account(login) is not { } account || account.Login != login ||
        account.Id != user.FindFirstValue(ClaimTypes.Sid))
        return Results.Unauthorized();
    return await next(context);
});
api.MapGet("/auth/me", (ClaimsPrincipal user) => new UserName(Login(user)));
api.MapGet("/contacts", (ClaimsPrincipal user) => state.Contacts(Login(user)));
api.MapPost("/contacts", (ClaimsPrincipal user, UserName peer) =>
{
    state.Invite(Login(user), peer.Login);
    return Results.NoContent();
});
api.MapPut("/contacts/{peer}", (ClaimsPrincipal user, string peer, ContactDecision decision) =>
{
    state.Decide(Login(user), peer, decision.Accept);
    return Results.NoContent();
});
api.MapDelete("/contacts/{peer}", (ClaimsPrincipal user, string peer) =>
{
    state.RemoveContact(Login(user), peer);
    return Results.NoContent();
});

api.MapGet("/rooms", (ClaimsPrincipal user) => state.Rooms(Login(user)));
api.MapGet("/rooms/{id:guid}", (ClaimsPrincipal user, Guid id) => state.Room(Login(user), id));
api.MapPost("/rooms", (ClaimsPrincipal user, OpenRoom request) =>
{
    var room = state.Open(Login(user), request);
    return Results.Created($"/rooms/{room.Id}", room);
});
api.MapPut("/rooms/{id:guid}/connection", (ClaimsPrincipal user, Guid id, JoinRoom request) =>
    state.Join(Login(user), id, request.PublicKey));
api.MapDelete("/rooms/{id:guid}/connection", (ClaimsPrincipal user, Guid id, bool? both) =>
    state.Leave(Login(user), id, both == true, false));
api.MapDelete("/rooms/{id:guid}", async (ClaimsPrincipal user, Guid id, CancellationToken token) =>
{
    state.Room(Login(user), id);
    var gate = broker.RoomLock(id);
    await gate.WaitAsync(token);
    try
    {
        var room = state.Leave(Login(user), id, true, true);
        await broker.DeleteAsync(room, CancellationToken.None);
        return Results.NoContent();
    }
    finally { gate.Release(); }
});

api.MapPost("/rooms/{id:guid}/messages", async (
    ClaimsPrincipal user, Guid id, EncryptedFragment fragment, CancellationToken token) =>
{
    string login = Login(user);
    state.Room(login, id);
    var gate = broker.RoomLock(id);
    await gate.WaitAsync(token);
    try
    {
        var room = state.Room(login, id);
        if (!room.Ready) throw new ChatError(409, "Оба участника должны быть подключены.");
        ValidateFragment(room.Settings, fragment);
        if (fragment.Count > 0)
            state.CheckDelivery(id, login, fragment.MessageId);
        await broker.SendAsync(room, room.Peer(login), fragment, token);
        state.TrackDelivery(id, login, fragment);
        return Results.Accepted();
    }
    finally { gate.Release(); }
});

api.MapPost("/rooms/{id:guid}/messages/receive", async (Guid id, HttpContext context) =>
{
    string login = Login(context.User);
    state.Room(login, id);
    var gate = broker.RoomLock(id);
    await gate.WaitAsync(context.RequestAborted);
    try
    {
        var room = state.Room(login, id);
        if (room.Closed || !room.IsOnline(login)) throw new ChatError(409, "Подключись к чату.");
        string sender = room.Peer(login);
        var delivery = await broker.ReceiveAsync(room, login,
            fragment => state.CanDiscardFragment(id, sender, fragment), context.RequestAborted);
        context.Response.Headers.CacheControl = "no-store";
        return delivery is null ? Results.NoContent() : Results.Json(delivery);
    }
    finally { gate.Release(); }
});

api.MapPut("/rooms/{id:guid}/messages/receive/{receipt:guid}", async (
    ClaimsPrincipal user, Guid id, Guid receipt, CancellationToken token) =>
{
    string login = Login(user);
    state.Room(login, id);
    var gate = broker.RoomLock(id);
    await gate.WaitAsync(token);
    try
    {
        await broker.ConfirmAsync(id, login, receipt);
        return Results.NoContent();
    }
    finally { gate.Release(); }
});

api.MapGet("/rooms/{id:guid}/delivery", (ClaimsPrincipal user, Guid id) =>
    state.DeliveryUpdates(Login(user), id));
api.MapPut("/rooms/{id:guid}/delivery/{message:guid}", async (
    ClaimsPrincipal user, Guid id, Guid message, DeliveryReceipt receipt, CancellationToken token) =>
{
    string login = Login(user);
    state.Room(login, id);
    var gate = broker.RoomLock(id);
    await gate.WaitAsync(token);
    try
    {
        state.RecordReceipt(login, id, message, receipt.Status);
        return Results.NoContent();
    }
    finally { gate.Release(); }
});

await app.RunAsync(app.Configuration["Chat:ListenUrl"] ?? "http://127.0.0.1:6767");

static string Login(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier)!;

static void ValidateFragment(ChatSettings settings, EncryptedFragment fragment)
{
    int ivSize = settings.Mode == CryptoLab1.EncryptionMode.Ecb ? 0 : settings.BlockSize;
    int deltaSize = settings.Mode == CryptoLab1.EncryptionMode.RandomDelta ? settings.BlockSize : 0;
    int partSize = EncryptedFragment.PartSize;
    if (fragment.Attachment)
    {
        partSize = fragment.Index == 0
            ? EncryptedFragment.AttachmentHeaderSize
            : EncryptedFragment.AttachmentPartSize;
    }
    int maxParts = fragment.Attachment
        ? (int)EncryptedFragment.AttachmentPartCount(EncryptedFragment.MaxAttachmentBytes)
        : EncryptedFragment.MaxParts;
    bool validPayload = fragment.Count == 0
        ? fragment.Index == 0 && fragment.PlainLength == 0 && fragment.Ciphertext is { Length: 0 }
        : fragment.Count >= 1 && fragment.Count <= maxParts &&
          fragment.Index >= 0 && fragment.Index < fragment.Count &&
          fragment.PlainLength > 0 && fragment.PlainLength <= partSize &&
          (fragment.Attachment && fragment.Index == 0 || fragment.Index == fragment.Count - 1 ||
              fragment.PlainLength == partSize) &&
          fragment.Ciphertext is { Length: > 0 } && fragment.Ciphertext.Length <= partSize + 16 &&
          fragment.Ciphertext.Length % settings.BlockSize == 0;
    if (!validPayload || fragment.MessageId == Guid.Empty || fragment.Tag is not { Length: 32 } ||
        fragment.Iv is null || fragment.Iv.Length != ivSize ||
        fragment.Delta is null || fragment.Delta.Length != deltaSize)
        throw new ChatError(400, "Некорректный зашифрованный фрагмент.");
}
