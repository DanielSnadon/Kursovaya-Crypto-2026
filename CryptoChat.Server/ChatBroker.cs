using System.Collections.Concurrent;
using System.Text.Json;
using CryptoChat;
using RabbitMQ.Client;

internal sealed class ChatBroker(IConnection connection)
{
    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> roomLocks = new();

    public SemaphoreSlim RoomLock(Guid id) => roomLocks.GetOrAdd(id, _ => new(1, 1));

    public async Task SendAsync(RoomInfo room, string peer, EncryptedFragment fragment, CancellationToken token)
    {
        var options = new CreateChannelOptions(publisherConfirmationsEnabled: true,
            publisherConfirmationTrackingEnabled: true);
        await using var channel = await connection.CreateChannelAsync(options, token);
        string queue = await DeclareAsync(channel, room, peer, token);
        await channel.BasicPublishAsync("", queue, mandatory: true,
            basicProperties: new BasicProperties { ContentType = "application/json" },
            body: JsonSerializer.SerializeToUtf8Bytes(fragment, json), cancellationToken: token);
    }

    public async Task DeliverAsync(RoomInfo room, string recipient, HttpContext context)
    {
        var token = context.RequestAborted;
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        string queue = await DeclareAsync(channel, room, recipient, token);
        var delivery = await channel.BasicGetAsync(queue, autoAck: false, cancellationToken: token);
        if (delivery is null)
        {
            context.Response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        context.Response.Headers.CacheControl = "no-store";
        context.Response.ContentType = "application/json";
        context.Response.ContentLength = delivery.Body.Length;
        await context.Response.Body.WriteAsync(delivery.Body, token);
        await context.Response.CompleteAsync();
        await channel.BasicAckAsync(delivery.DeliveryTag, multiple: false);
    }

    public async Task DeleteAsync(RoomInfo room, CancellationToken token)
    {
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        foreach (string recipient in new[] { room.Alice, room.Bob })
        {
            string queue = await DeclareAsync(channel, room, recipient, token);
            await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false, cancellationToken: token);
        }
    }

    private static async Task<string> DeclareAsync(IChannel channel, RoomInfo room, string recipient,
        CancellationToken token)
    {
        string queue = $"chat-{room.Id:N}-{(recipient == room.Alice ? "alice" : "bob")}";
        await channel.QueueDeclareAsync(queue, durable: false, exclusive: true, autoDelete: false,
            arguments: null, cancellationToken: token);
        return queue;
    }
}
