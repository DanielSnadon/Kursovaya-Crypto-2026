using System.Collections.Concurrent;
using System.Text.Json;
using CryptoChat;
using RabbitMQ.Client;

internal sealed class ChatBroker(IConnection connection)
{
    private readonly JsonSerializerOptions json = new(JsonSerializerDefaults.Web);
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> roomLocks = new();
    private readonly ConcurrentDictionary<(Guid Room, string Recipient), PendingDelivery> pending = new();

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

    public async Task<FragmentDelivery?> ReceiveAsync(RoomInfo room, string recipient,
        Func<EncryptedFragment, bool> canDiscard, CancellationToken token)
    {
        var key = (room.Id, recipient);
        if (pending.TryGetValue(key, out var previous))
        {
            if (previous.Channel.IsOpen && !canDiscard(previous.Delivery.Fragment))
                return previous.Delivery;

            await ConfirmAsync(room.Id, recipient, previous.Delivery.Receipt);
        }

        var channel = await connection.CreateChannelAsync(cancellationToken: token);
        bool reserved = false;
        try
        {
            string queue = await DeclareAsync(channel, room, recipient, token);
            const int MaxDiscardPerRequest = 32;
            for (int skipped = 0; skipped < MaxDiscardPerRequest; skipped++)
            {
                var message = await channel.BasicGetAsync(queue, autoAck: false, cancellationToken: token);
                if (message is null)
                    return null;

                var fragment = JsonSerializer.Deserialize<EncryptedFragment>(message.Body.Span, json)
                    ?? throw new InvalidDataException("Пустой фрагмент в очереди.");
                if (canDiscard(fragment))
                {
                    await channel.BasicAckAsync(message.DeliveryTag, multiple: false);
                    continue;
                }

                var delivery = new FragmentDelivery(Guid.NewGuid(), fragment);
                pending[key] = new PendingDelivery(channel, message.DeliveryTag, delivery);
                reserved = true;
                return delivery;
            }

            return null;
        }
        finally
        {
            if (!reserved)
                await channel.DisposeAsync();
        }
    }

    public async Task ConfirmAsync(Guid room, string recipient, Guid receipt)
    {
        var key = (room, recipient);
        if (!pending.TryGetValue(key, out var previous) || previous.Delivery.Receipt != receipt)
            return;

        try
        {
            if (previous.Channel.IsOpen)
                await previous.Channel.BasicAckAsync(previous.Tag, multiple: false);
        }
        finally
        {
            pending.TryRemove(key, out _);
            await previous.Channel.DisposeAsync();
        }
    }

    public async Task DeleteAsync(RoomInfo room, CancellationToken token)
    {
        await using var channel = await connection.CreateChannelAsync(cancellationToken: token);
        foreach (string recipient in new[] { room.Alice, room.Bob })
        {
            if (pending.TryRemove((room.Id, recipient), out var previous))
                await previous.Channel.DisposeAsync();
            string queue = await DeclareAsync(channel, room, recipient, token);
            await channel.QueueDeleteAsync(queue, ifUnused: false, ifEmpty: false, cancellationToken: token);
        }
    }

    private sealed record PendingDelivery(IChannel Channel, ulong Tag, FragmentDelivery Delivery);

    private static async Task<string> DeclareAsync(IChannel channel, RoomInfo room, string recipient,
        CancellationToken token)
    {
        string queue = $"chat-{room.Id:N}-{(recipient == room.Alice ? "alice" : "bob")}";
        await channel.QueueDeclareAsync(queue, durable: false, exclusive: true, autoDelete: false,
            arguments: null, cancellationToken: token);
        return queue;
    }
}
