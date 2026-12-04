using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using RabbitMQ.Client;

var app = WebApplication.CreateBuilder(args).Build();
var rooms = new ConcurrentDictionary<Guid, RoomExchange>();

var rabbitMq = new ConnectionFactory
{
    Uri = new Uri(app.Configuration["RabbitMq:Uri"] ?? "amqp://chat_demo:chat_demo_local@127.0.0.1:5672/")
};

await using var rabbitConnection = await rabbitMq.CreateConnectionAsync();
var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);

app.MapPost("/rooms", (CreateRoom request) =>
{
    if (request.AlicePublicKey is not { Length: 256 } || request.Salt is not { Length: 32 })
    {
        return Results.BadRequest("Ошибка: неверная длина открытого значения или salt.");
    }

    Guid id = Guid.NewGuid();
    rooms[id] = new RoomExchange(request.AlicePublicKey, request.Salt, null);

    return Results.Created($"/rooms/{id}", id);
});

app.MapPut("/rooms/{id:guid}/answer", (Guid id, AnswerRoom request) =>
{
    if (request.BobPublicKey is not { Length: 256 })
        return Results.BadRequest("Ошибка: неверная длина открытого значения.");

    if (!rooms.TryGetValue(id, out var room))
        return Results.NotFound();

    if (room.BobPublicKey is { } savedKey)
    {
        if (savedKey.SequenceEqual(request.BobPublicKey))
            return Results.Ok(room);

        return Results.Conflict("Ошибка: ответ для этой комнаты уже сохранён.");
    }

    var answeredRoom = room with { BobPublicKey = request.BobPublicKey };
    if (!rooms.TryUpdate(id, answeredRoom, room))
        return Results.Conflict("Ошибка: комната уже обновлена другим запросом.");

    return Results.Ok(answeredRoom);
});

app.MapGet("/rooms/{id:guid}", (Guid id) =>
{
    if (!rooms.TryGetValue(id, out var room))
        return Results.NotFound();

    return Results.Ok(room);
});

app.MapPost("/rooms/{id:guid}/messages/{recipient}", async (Guid id, string recipient, EncryptedMessage message, CancellationToken cancellationToken) =>
{
    if (recipient is not ("alice" or "bob"))
    {
        return Results.BadRequest("Ошибка: получатель должен быть alice или bob.");
    }

    if (!rooms.TryGetValue(id, out var room))
        return Results.NotFound();

    if (room.BobPublicKey is null)
        return Results.Conflict("Боб ещё не ответил.");

    if (message.Iv is not { Length: 8 or 16 } ||
        message.Ciphertext is not { Length: > 0 } ||
        message.Ciphertext.Length % message.Iv.Length != 0)
    {
        return Results.BadRequest("Некорректный размер IV или шифртекста.");
    }

    var options = new CreateChannelOptions(publisherConfirmationsEnabled: true, publisherConfirmationTrackingEnabled: true);

    await using var channel = await rabbitConnection.CreateChannelAsync(options, cancellationToken);

    string queue = await DeclareRoomQueueAsync(channel, id, recipient, cancellationToken);
    byte[] body = JsonSerializer.SerializeToUtf8Bytes(message, json);

    await channel.BasicPublishAsync(
        exchange: "",
        routingKey: queue,
        mandatory: true,
        basicProperties: new BasicProperties { ContentType = "application/json" },
        body: body,
        cancellationToken: cancellationToken);

    return Results.Accepted();
});

app.MapPost("/rooms/{id:guid}/messages/{recipient}/receive", async (Guid id, string recipient, HttpContext context) =>
{
    if (recipient is not ("alice" or "bob"))
    {
        context.Response.StatusCode = StatusCodes.Status400BadRequest;
        return;
    }

    if (!rooms.TryGetValue(id, out var room))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    if (room.BobPublicKey is null)
    {
        context.Response.StatusCode = StatusCodes.Status409Conflict;
        return;
    }

    CancellationToken cancellationToken = context.RequestAborted;

    await using var channel = await rabbitConnection.CreateChannelAsync(cancellationToken: cancellationToken);

    string queue = await DeclareRoomQueueAsync(channel, id, recipient, cancellationToken);
    var delivery = await channel.BasicGetAsync(queue, autoAck: false, cancellationToken: cancellationToken);

    if (delivery is null)
    {
        context.Response.StatusCode = StatusCodes.Status204NoContent;
        return;
    }

    context.Response.ContentType = "application/json";
    context.Response.Headers.CacheControl = "no-store";
    context.Response.ContentLength = delivery.Body.Length;

    await context.Response.Body.WriteAsync(delivery.Body, cancellationToken);
    await context.Response.CompleteAsync();

    await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
});

await app.RunAsync("http://127.0.0.1:6767");

static async Task<string> DeclareRoomQueueAsync(
    IChannel channel, Guid id, string recipient, CancellationToken cancellationToken)
{
    string queue = $"chat-{id:N}-to-{recipient}";

    await channel.QueueDeclareAsync(
        queue, durable: false, exclusive: true, autoDelete: false,
        arguments: null, cancellationToken: cancellationToken);

    return queue;
}

record EncryptedMessage(byte[] Iv, byte[] Ciphertext);
record CreateRoom(byte[] AlicePublicKey, byte[] Salt);
record AnswerRoom(byte[] BobPublicKey);
record RoomExchange(byte[] AlicePublicKey, byte[] Salt, byte[]? BobPublicKey);