using CryptoChat;

internal sealed class ChatState
{
    private readonly object sync = new();
    private readonly Dictionary<string, string> accounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<(string From, string To)> invitations = new();
    private readonly HashSet<(string First, string Second)> contacts = new();
    private readonly Dictionary<Guid, RoomInfo> rooms = new();
    private readonly Dictionary<Guid, Dictionary<(string Sender, Guid Message), string>> deliveries = new();

    public bool Register(string login, string hash)
    {
        lock (sync) return accounts.TryAdd(login, hash);
    }

    public (string Login, string Hash)? Account(string login)
    {
        lock (sync)
        {
            if (!accounts.TryGetValue(login, out var hash)) return null;
            return (accounts.Keys.First(name => StringComparer.OrdinalIgnoreCase.Equals(name, login)), hash);
        }
    }

    public ContactInfo[] Contacts(string user)
    {
        lock (sync)
        {
            return contacts.Where(pair => pair.First == user || pair.Second == user)
                .Select(pair => new ContactInfo(pair.First == user ? pair.Second : pair.First, "accepted"))
                .Concat(invitations.Where(pair => pair.From == user || pair.To == user)
                    .Select(pair => pair.From == user
                        ? new ContactInfo(pair.To, "outgoing")
                        : new ContactInfo(pair.From, "incoming")))
                .OrderBy(item => item.Login, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public void Invite(string user, string peer)
    {
        lock (sync)
        {
            peer = ResolvePeer(user, peer);
            if (contacts.Contains(Pair(user, peer)) || invitations.Contains((peer, user)))
                throw new ChatError(409, "Контакт уже добавлен или ожидает твоего решения.");
            invitations.Add((user, peer));
        }
    }

    public void Decide(string user, string peer, bool accept)
    {
        lock (sync)
        {
            peer = ResolvePeer(user, peer);
            if (!invitations.Remove((peer, user))) throw new ChatError(404, "Запрос не найден.");
            if (accept) contacts.Add(Pair(user, peer));
        }
    }

    public void RemoveContact(string user, string peer)
    {
        lock (sync)
        {
            peer = ResolvePeer(user, peer);
            if (!contacts.Remove(Pair(user, peer))) throw new ChatError(404, "Контакт не найден.");
        }
    }

    public RoomInfo[] Rooms(string user)
    {
        lock (sync) return rooms.Values.Where(room => room.Contains(user)).Reverse().ToArray();
    }

    public RoomInfo Open(string user, OpenRoom request)
    {
        lock (sync)
        {
            string peer = ResolvePeer(user, request.Peer);
            if (!contacts.Contains(Pair(user, peer)))
                throw new ChatError(409, "Сначала добавь пользователя в контакты.");
            if (request.Settings is null || !request.Settings.IsValid ||
                request.PublicKey is not { Length: 256 } || request.Salt is not { Length: 32 })
                throw new ChatError(400, "Проверь настройки и параметры обмена ключами.");
            var room = new RoomInfo(Guid.NewGuid(), user, peer, request.Settings, request.PublicKey,
                null, request.Salt, true, false, false);
            rooms.Add(room.Id, room);
            deliveries.Add(room.Id, new());
            return room;
        }
    }

    public RoomInfo Room(string user, Guid id)
    {
        lock (sync)
        {
            if (!rooms.TryGetValue(id, out var room) || !room.Contains(user))
                throw new ChatError(404, "Чат не найден.");
            return room;
        }
    }

    public RoomInfo Join(string user, Guid id, byte[]? key)
    {
        lock (sync)
        {
            var room = Room(user, id);
            if (room.Closed) throw new ChatError(409, "Чат закрыт.");
            if (user == room.Alice)
            {
                if (key is not { Length: 256 } || !room.AlicePublicKey.AsSpan().SequenceEqual(key))
                    throw new ChatError(409, "У инициатора изменилось открытое значение.");
                room = room with { AliceOnline = true };
            }
            else
            {
                if (key is not { Length: 256 }) throw new ChatError(400, "Укажи открытое значение.");
                if (room.BobPublicKey is { } savedKey && !savedKey.AsSpan().SequenceEqual(key))
                    throw new ChatError(409, "У участника изменилось открытое значение.");
                room = room with { BobPublicKey = key, BobOnline = true };
            }
            rooms[id] = room;
            return room;
        }
    }

    public void TrackDelivery(Guid room, string sender, EncryptedFragment fragment)
    {
        lock (sync)
        {
            var messages = deliveries[room];
            var key = (sender, fragment.MessageId);
            if (fragment.Count > 0) messages.TryAdd(key, DeliveryStates.Pending);
            else if (messages.TryGetValue(key, out string? status) && status == DeliveryStates.Pending)
                messages[key] = DeliveryStates.Undelivered;
        }
    }

    public DeliveryUpdate[] DeliveryUpdates(string sender, Guid id)
    {
        lock (sync)
        {
            Room(sender, id);
            return deliveries[id].Where(item => item.Key.Sender == sender && DeliveryStates.IsFinal(item.Value))
                .Select(item => new DeliveryUpdate(item.Key.Message, item.Value)).ToArray();
        }
    }

    public void RecordReceipt(string recipient, Guid id, Guid message, string status)
    {
        lock (sync)
        {
            var room = Room(recipient, id);
            var messages = deliveries[id];
            var key = (room.Peer(recipient), message);
            if (!messages.TryGetValue(key, out string? current)) throw new ChatError(404, "Сообщение не найдено.");
            if (!DeliveryStates.IsFinal(status)) throw new ChatError(400, "Недопустимый статус доставки.");
            if (current == DeliveryStates.Pending || status == DeliveryStates.Delivered)
                messages[key] = status;
        }
    }

    public RoomInfo Leave(string user, Guid id, bool everyone, bool close)
    {
        lock (sync)
        {
            var room = Room(user, id);
            room = room with
            {
                AliceOnline = !(everyone || close || user == room.Alice) && room.AliceOnline,
                BobOnline = !(everyone || close || user == room.Bob) && room.BobOnline,
                Closed = room.Closed || close
            };
            rooms[id] = room;
            if (close)
            {
                var roomDeliveries = deliveries[id];
                var pending = roomDeliveries.Where(item => item.Value == DeliveryStates.Pending)
                    .Select(item => item.Key).ToArray();
                foreach (var key in pending) roomDeliveries[key] = DeliveryStates.Undelivered;
            }
            return room;
        }
    }

    private string ResolvePeer(string user, string peer)
    {
        if (string.IsNullOrWhiteSpace(peer)) throw new ChatError(400, "Укажи логин.");
        var account = Account(peer.Trim()) ?? throw new ChatError(404, "Пользователь не найден.");
        if (account.Login == user) throw new ChatError(400, "Укажи логин другого пользователя.");
        return account.Login;
    }

    private static (string First, string Second) Pair(string left, string right) =>
        string.CompareOrdinal(left, right) < 0 ? (left, right) : (right, left);
}

internal sealed class ChatError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
