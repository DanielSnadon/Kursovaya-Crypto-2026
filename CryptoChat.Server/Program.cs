using System.Collections.Concurrent;

var app = WebApplication.CreateBuilder(args).Build();
var rooms = new ConcurrentDictionary<Guid, RoomExchange>();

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

app.Run("http://127.0.0.1:6767");

record CreateRoom(byte[] AlicePublicKey, byte[] Salt);
record AnswerRoom(byte[] BobPublicKey);
record RoomExchange(byte[] AlicePublicKey, byte[] Salt, byte[]? BobPublicKey);