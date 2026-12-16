using CryptoChat;
using CryptoLab1;
using Microsoft.Data.Sqlite;

internal sealed class ChatState : IDisposable
{
    private readonly object sync = new();
    private readonly SqliteConnection db;

    private const string RoomColumns = "id, alice, bob, algorithm, mode, padding, " +
        "alice_public_key, bob_public_key, salt, alice_online, bob_online, closed";

    public ChatState(string path)
    {
        path = Path.GetFullPath(path);
        string directory = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
        else Directory.CreateDirectory(directory,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var fileOptions = new FileStreamOptions
        {
            Mode = FileMode.OpenOrCreate,
            Access = FileAccess.ReadWrite,
            Share = FileShare.ReadWrite
        };
        if (!OperatingSystem.IsWindows())
            fileOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (File.Open(path, fileOptions)) { }

        db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            ForeignKeys = true,
            Pooling = false
        }.ToString());

        try
        {
            db.Open();
            Execute("PRAGMA journal_mode=WAL;");
            Initialize();
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private void Initialize()
    {
        using var transaction = db.BeginTransaction();
        using var query = Command("""
            CREATE TABLE IF NOT EXISTS accounts (
                login TEXT PRIMARY KEY NOT NULL,
                login_key TEXT NOT NULL UNIQUE,
                id TEXT NOT NULL UNIQUE,
                password_hash TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS invitations (
                sender TEXT NOT NULL REFERENCES accounts(login),
                recipient TEXT NOT NULL REFERENCES accounts(login),
                PRIMARY KEY (sender, recipient),
                CHECK (sender <> recipient)
            );
            CREATE TABLE IF NOT EXISTS contacts (
                first TEXT NOT NULL REFERENCES accounts(login),
                second TEXT NOT NULL REFERENCES accounts(login),
                PRIMARY KEY (first, second),
                CHECK (first <> second)
            );
            CREATE TABLE IF NOT EXISTS rooms (
                id TEXT PRIMARY KEY NOT NULL,
                alice TEXT NOT NULL REFERENCES accounts(login),
                bob TEXT NOT NULL REFERENCES accounts(login),
                algorithm INTEGER NOT NULL,
                mode INTEGER NOT NULL,
                padding INTEGER NOT NULL,
                alice_public_key BLOB NOT NULL CHECK (length(alice_public_key) = 256),
                bob_public_key BLOB CHECK (bob_public_key IS NULL OR length(bob_public_key) = 256),
                salt BLOB NOT NULL CHECK (length(salt) = 32),
                alice_online INTEGER NOT NULL CHECK (alice_online IN (0, 1)),
                bob_online INTEGER NOT NULL CHECK (bob_online IN (0, 1)),
                closed INTEGER NOT NULL CHECK (closed IN (0, 1)),
                CHECK (alice <> bob)
            );
            CREATE TABLE IF NOT EXISTS deliveries (
                room TEXT NOT NULL REFERENCES rooms(id),
                sender TEXT NOT NULL REFERENCES accounts(login),
                message TEXT NOT NULL,
                status TEXT NOT NULL CHECK (status IN ('pending', 'delivered', 'undelivered', 'error')),
                PRIMARY KEY (room, sender, message)
            );
            UPDATE rooms SET alice_online = 0, bob_online = 0
                WHERE alice_online = 1 OR bob_online = 1;
            UPDATE deliveries SET status = 'undelivered' WHERE status = 'pending';
            """);
        query.Transaction = transaction;
        query.ExecuteNonQuery();
        transaction.Commit();
    }

    public bool Register(string login, string hash)
    {
        lock (sync)
        {
            return Execute("""
                INSERT INTO accounts(login, login_key, id, password_hash)
                VALUES ($login, $key, $id, $hash) ON CONFLICT DO NOTHING
                """, ("$login", login), ("$key", LoginKey(login)),
                ("$id", Guid.NewGuid().ToString()), ("$hash", hash)) == 1;
        }
    }

    public (string Login, string Hash, string Id)? Account(string login)
    {
        lock (sync)
        {
            using var query = Command("SELECT login, password_hash, id FROM accounts WHERE login_key = $key",
                ("$key", LoginKey(login)));
            using var reader = query.ExecuteReader();
            if (!reader.Read()) return null;
            return (reader.GetString(0), reader.GetString(1), reader.GetString(2));
        }
    }

    public ContactInfo[] Contacts(string user)
    {
        lock (sync)
        {
            using var query = Command("""
                SELECT CASE WHEN first = $user THEN second ELSE first END, 'accepted'
                FROM contacts WHERE first = $user OR second = $user
                UNION ALL
                SELECT CASE WHEN sender = $user THEN recipient ELSE sender END,
                    CASE WHEN sender = $user THEN 'outgoing' ELSE 'incoming' END
                FROM invitations WHERE sender = $user OR recipient = $user
                """, ("$user", user));
            using var reader = query.ExecuteReader();
            var result = new List<ContactInfo>();
            while (reader.Read())
                result.Add(new ContactInfo(reader.GetString(0), reader.GetString(1)));
            return result.OrderBy(item => item.Login, StringComparer.OrdinalIgnoreCase).ToArray();
        }
    }

    public void Invite(string user, string peer)
    {
        lock (sync)
        {
            peer = ResolvePeer(user, peer);
            var (first, second) = Pair(user, peer);
            using var query = Command("""
                SELECT EXISTS(SELECT 1 FROM contacts WHERE first = $first AND second = $second)
                    OR EXISTS(SELECT 1 FROM invitations WHERE sender = $peer AND recipient = $user)
                """, ("$first", first), ("$second", second), ("$peer", peer), ("$user", user));
            if ((long)query.ExecuteScalar()! != 0)
                throw new ChatError(409, "Контакт уже добавлен или ожидает твоего решения.");
            Execute("""
                INSERT INTO invitations(sender, recipient) VALUES ($user, $peer)
                ON CONFLICT(sender, recipient) DO NOTHING
                """, ("$user", user), ("$peer", peer));
        }
    }

    public void Decide(string user, string peer, bool accept)
    {
        lock (sync)
        {
            peer = ResolvePeer(user, peer);
            using var transaction = db.BeginTransaction();
            using var remove = Command("DELETE FROM invitations WHERE sender = $peer AND recipient = $user",
                ("$peer", peer), ("$user", user));
            remove.Transaction = transaction;
            if (remove.ExecuteNonQuery() == 0) throw new ChatError(404, "Запрос не найден.");

            if (accept)
            {
                var (first, second) = Pair(user, peer);
                using var insert = Command("""
                    INSERT INTO contacts(first, second) VALUES ($first, $second)
                    ON CONFLICT(first, second) DO NOTHING
                    """, ("$first", first), ("$second", second));
                insert.Transaction = transaction;
                insert.ExecuteNonQuery();
            }
            transaction.Commit();
        }
    }

    public void RemoveContact(string user, string peer)
    {
        lock (sync)
        {
            peer = ResolvePeer(user, peer);
            var (first, second) = Pair(user, peer);
            if (Execute("DELETE FROM contacts WHERE first = $first AND second = $second",
                ("$first", first), ("$second", second)) == 0)
                throw new ChatError(404, "Контакт не найден.");
        }
    }

    public RoomInfo[] Rooms(string user)
    {
        lock (sync)
        {
            using var query = Command($"SELECT {RoomColumns} FROM rooms WHERE alice = $user OR bob = $user ORDER BY rowid DESC",
                ("$user", user));
            using var reader = query.ExecuteReader();
            var result = new List<RoomInfo>();
            while (reader.Read()) result.Add(ReadRoom(reader));
            return result.ToArray();
        }
    }

    public RoomInfo Open(string user, OpenRoom request)
    {
        lock (sync)
        {
            string peer = ResolvePeer(user, request.Peer);
            var (first, second) = Pair(user, peer);
            using var check = Command("SELECT EXISTS(SELECT 1 FROM contacts WHERE first = $first AND second = $second)",
                ("$first", first), ("$second", second));
            if ((long)check.ExecuteScalar()! == 0)
                throw new ChatError(409, "Сначала добавь пользователя в контакты.");
            if (request.Settings is null || !request.Settings.IsValid ||
                request.PublicKey is not { Length: 256 } || request.Salt is not { Length: 32 })
                throw new ChatError(400, "Проверь настройки и параметры обмена ключами.");
            var room = new RoomInfo(Guid.NewGuid(), user, peer, request.Settings, request.PublicKey,
                null, request.Salt, true, false, false);
            Execute("""
                INSERT INTO rooms(id, alice, bob, algorithm, mode, padding,
                    alice_public_key, bob_public_key, salt, alice_online, bob_online, closed)
                VALUES ($id, $alice, $bob, $algorithm, $mode, $padding, $key, NULL, $salt, 1, 0, 0)
                """, ("$id", room.Id.ToString()), ("$alice", room.Alice), ("$bob", room.Bob),
                ("$algorithm", (int)room.Settings.Algorithm), ("$mode", (int)room.Settings.Mode),
                ("$padding", (int)room.Settings.Padding), ("$key", room.AlicePublicKey), ("$salt", room.Salt));
            return room;
        }
    }

    public RoomInfo Room(string user, Guid id)
    {
        lock (sync)
        {
            using var query = Command($"SELECT {RoomColumns} FROM rooms WHERE id = $id AND (alice = $user OR bob = $user)",
                ("$id", id.ToString()), ("$user", user));
            using var reader = query.ExecuteReader();
            if (!reader.Read()) throw new ChatError(404, "Чат не найден.");
            return ReadRoom(reader);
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
            SaveRoom(room);
            return room;
        }
    }

    public void CheckDelivery(Guid room, string sender, Guid message)
    {
        switch (DeliveryStatus(room, sender, message))
        {
            case DeliveryStates.Undelivered:
                throw new ChatError(410, "Передача отменена получателем.");
            case DeliveryStates.Error:
                throw new ChatError(422, "Получатель не смог обработать сообщение.");
            case DeliveryStates.Delivered:
                throw new ChatError(409, "Сообщение уже доставлено.");
        }
    }

    public bool CanDiscardFragment(Guid room, string sender, EncryptedFragment fragment) =>
        fragment.Count > 0 &&
        DeliveryStatus(room, sender, fragment.MessageId) is DeliveryStates.Undelivered or DeliveryStates.Error;

    private string? DeliveryStatus(Guid room, string sender, Guid message)
    {
        lock (sync)
        {
            using var query = Command(
                "SELECT status FROM deliveries WHERE room = $room AND sender = $sender AND message = $message",
                ("$room", room.ToString()), ("$sender", sender), ("$message", message.ToString()));
            return query.ExecuteScalar() as string;
        }
    }

    public void TrackDelivery(Guid room, string sender, EncryptedFragment fragment)
    {
        lock (sync)
        {
            if (fragment.Count > 0)
                Execute("""
                    INSERT INTO deliveries(room, sender, message, status) VALUES ($room, $sender, $message, 'pending')
                    ON CONFLICT(room, sender, message) DO NOTHING
                    """, ("$room", room.ToString()), ("$sender", sender), ("$message", fragment.MessageId.ToString()));
            else
                Execute("""
                    INSERT INTO deliveries(room, sender, message, status) VALUES ($room, $sender, $message, 'undelivered')
                    ON CONFLICT(room, sender, message) DO UPDATE SET status = 'undelivered'
                    WHERE deliveries.status = 'pending'
                    """, ("$room", room.ToString()), ("$sender", sender), ("$message", fragment.MessageId.ToString()));
        }
    }

    public DeliveryUpdate[] DeliveryUpdates(string sender, Guid id)
    {
        lock (sync)
        {
            Room(sender, id);
            using var query = Command("""
                SELECT message, status FROM deliveries
                WHERE room = $room AND sender = $sender AND status <> 'pending'
                """, ("$room", id.ToString()), ("$sender", sender));
            using var reader = query.ExecuteReader();
            var result = new List<DeliveryUpdate>();
            while (reader.Read())
                result.Add(new DeliveryUpdate(Guid.Parse(reader.GetString(0)), reader.GetString(1)));
            return result.ToArray();
        }
    }

    public void RecordReceipt(string recipient, Guid id, Guid message, string status)
    {
        lock (sync)
        {
            var room = Room(recipient, id);
            string sender = room.Peer(recipient);
            using var query = Command("SELECT status FROM deliveries WHERE room = $room AND sender = $sender AND message = $message",
                ("$room", id.ToString()), ("$sender", sender), ("$message", message.ToString()));
            if (query.ExecuteScalar() is not string current) throw new ChatError(404, "Сообщение не найдено.");
            if (!DeliveryStates.IsFinal(status)) throw new ChatError(400, "Недопустимый статус доставки.");
            if (current == DeliveryStates.Pending || status == DeliveryStates.Delivered)
                Execute("UPDATE deliveries SET status = $status WHERE room = $room AND sender = $sender AND message = $message",
                    ("$status", status), ("$room", id.ToString()), ("$sender", sender), ("$message", message.ToString()));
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
            using var transaction = db.BeginTransaction();
            SaveRoom(room, transaction);
            if (close)
            {
                using var query = Command("UPDATE deliveries SET status = 'undelivered' WHERE room = $room AND status = 'pending'",
                    ("$room", id.ToString()));
                query.Transaction = transaction;
                query.ExecuteNonQuery();
            }
            transaction.Commit();
            return room;
        }
    }

    private void SaveRoom(RoomInfo room, SqliteTransaction? transaction = null)
    {
        using var query = Command("""
            UPDATE rooms SET bob_public_key = $key, alice_online = $alice, bob_online = $bob, closed = $closed
            WHERE id = $id
            """, ("$key", room.BobPublicKey), ("$alice", room.AliceOnline), ("$bob", room.BobOnline),
            ("$closed", room.Closed), ("$id", room.Id.ToString()));
        query.Transaction = transaction;
        query.ExecuteNonQuery();
    }

    private static RoomInfo ReadRoom(SqliteDataReader reader) => new(
        Guid.Parse(reader.GetString(0)), reader.GetString(1), reader.GetString(2),
        new ChatSettings((CipherAlgorithm)reader.GetInt32(3), (EncryptionMode)reader.GetInt32(4),
            (PaddingScheme)reader.GetInt32(5)),
        (byte[])reader.GetValue(6), reader.IsDBNull(7) ? null : (byte[])reader.GetValue(7),
        (byte[])reader.GetValue(8), reader.GetBoolean(9), reader.GetBoolean(10), reader.GetBoolean(11));

    private string ResolvePeer(string user, string peer)
    {
        if (string.IsNullOrWhiteSpace(peer)) throw new ChatError(400, "Укажи логин.");
        var account = Account(peer.Trim()) ?? throw new ChatError(404, "Пользователь не найден.");
        if (account.Login == user) throw new ChatError(400, "Укажи логин другого пользователя.");
        return account.Login;
    }

    private static string LoginKey(string login)
    {
        string upper = login.ToUpperInvariant();
        if (string.Equals(login, upper, StringComparison.OrdinalIgnoreCase)) return upper;

        char[] key = upper.ToCharArray();
        for (int i = 0; i < key.Length; i++)
            if (!login.AsSpan(i, 1).Equals(upper.AsSpan(i, 1), StringComparison.OrdinalIgnoreCase))
                key[i] = login[i];
        return new string(key);
    }

    private static (string First, string Second) Pair(string left, string right) =>
        string.CompareOrdinal(left, right) < 0 ? (left, right) : (right, left);

    private SqliteCommand Command(string sql, params (string Name, object? Value)[] parameters)
    {
        var query = db.CreateCommand();
        query.CommandText = sql;
        foreach (var (name, value) in parameters)
            query.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return query;
    }

    private int Execute(string sql, params (string Name, object? Value)[] parameters)
    {
        using var query = Command(sql, parameters);
        return query.ExecuteNonQuery();
    }

    public void Dispose() => db.Dispose();
}

internal sealed class ChatError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}
