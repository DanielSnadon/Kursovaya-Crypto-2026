using System.Security.Cryptography;
using System.Text;
using CryptoChat;
using Microsoft.Data.Sqlite;

internal sealed class ClientStore
{
    private readonly string connectionString;
    private readonly string attachmentFolder;

    public ClientStore(string path)
    {
        path = Path.GetFullPath(path);
        string folder = Path.GetDirectoryName(path)!;
        Directory.CreateDirectory(folder);
        attachmentFolder = path + ".files";
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(attachmentFolder);
        else Directory.CreateDirectory(attachmentFolder,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        if (!File.Exists(path))
        {
            using (File.Create(path)) { }
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }

        connectionString = new SqliteConnectionStringBuilder { DataSource = path }.ToString();
        using var db = Open();
        using var query = db.CreateCommand();
        query.CommandText = """
            PRAGMA journal_mode=WAL;
            CREATE TABLE IF NOT EXISTS room_keys (
                login TEXT NOT NULL, room TEXT NOT NULL, secret BLOB NOT NULL,
                PRIMARY KEY (login, room)
            );
            CREATE TABLE IF NOT EXISTS messages (
                login TEXT NOT NULL, room TEXT NOT NULL, id TEXT NOT NULL,
                outgoing INTEGER NOT NULL, created TEXT NOT NULL,
                kind TEXT NOT NULL, name TEXT NOT NULL, mime TEXT NOT NULL, body BLOB NOT NULL,
                caption TEXT, delivery TEXT,
                PRIMARY KEY (login, room, id, outgoing)
            );
            """;
        query.ExecuteNonQuery();

        using var migration = db.BeginTransaction();
        query.Transaction = migration;
        query.CommandText = "PRAGMA table_info(messages)";
        var columns = new HashSet<string>();
        using (var reader = query.ExecuteReader())
            while (reader.Read()) columns.Add(reader.GetString(1));
        if (!columns.Contains("caption"))
        {
            query.CommandText = "ALTER TABLE messages ADD COLUMN caption TEXT";
            query.ExecuteNonQuery();
        }
        if (!columns.Contains("delivery"))
        {
            query.CommandText = "ALTER TABLE messages ADD COLUMN delivery TEXT";
            query.ExecuteNonQuery();
        }
        if (!columns.Contains("attachment_size"))
        {
            query.CommandText = "ALTER TABLE messages ADD COLUMN attachment_size INTEGER";
            query.ExecuteNonQuery();
        }
        migration.Commit();
    }

    public byte[]? RoomKey(string login, Guid room)
    {
        using var db = Open();
        using var query = InRoom(db, login, room, "SELECT secret FROM room_keys WHERE login=$login AND room=$room");
        return query.ExecuteScalar() as byte[];
    }

    public void AddRoomKey(string login, Guid room, byte[] secret)
    {
        using var db = Open();
        using var query = InRoom(db, login, room,
            "INSERT OR IGNORE INTO room_keys(login, room, secret) VALUES ($login,$room,$secret)");
        query.Parameters.AddWithValue("$secret", secret);
        query.ExecuteNonQuery();
    }

    public void SaveText(string login, Guid room, Guid id, bool outgoing, byte[] text) =>
        InsertMessage(login, room, id, outgoing, new ChatContent("text", "", "text/plain", text), null);

    public string TemporaryAttachment() => Path.Combine(attachmentFolder, $".part-{Guid.NewGuid():N}");

    public void SaveAttachment(string login, Guid room, Guid id, bool outgoing,
        AttachmentHeader attachment, string temporaryPath)
    {
        string destination = AttachmentPath(login, room, id, outgoing);
        File.Move(temporaryPath, destination, overwrite: true);
        try
        {
            InsertMessage(login, room, id, outgoing,
                new ChatContent("file", attachment.Name, attachment.Mime, [], attachment.Caption), attachment.Length);
        }
        catch
        {
            File.Delete(destination);
            throw;
        }
    }

    private void InsertMessage(string login, Guid room, Guid id, bool outgoing, ChatContent message, long? attachmentSize)
    {
        using var db = Open();
        using var query = InRoom(db, login, room, """
            INSERT OR IGNORE INTO messages(login, room, id, outgoing, created, kind, name, mime, body, caption,
                                           delivery, attachment_size)
            VALUES ($login,$room,$id,$outgoing,$created,$kind,$name,$mime,$body,$caption,$delivery,$size)
            """);
        query.Parameters.AddWithValue("$id", id.ToString());
        query.Parameters.AddWithValue("$outgoing", outgoing);
        query.Parameters.AddWithValue("$created", DateTimeOffset.UtcNow.ToString("O"));
        query.Parameters.AddWithValue("$kind", message.Kind);
        query.Parameters.AddWithValue("$name", message.Name);
        query.Parameters.AddWithValue("$mime", message.Mime);
        query.Parameters.AddWithValue("$body", message.Data);
        query.Parameters.AddWithValue("$caption", (object?)message.Caption ?? DBNull.Value);
        query.Parameters.AddWithValue("$delivery", DeliveryStates.Pending);
        query.Parameters.AddWithValue("$size", (object?)attachmentSize ?? DBNull.Value);
        query.ExecuteNonQuery();
    }

    public void SetDelivery(string login, Guid room, Guid id, bool outgoing, string state)
    {
        using var db = Open();
        using var query = InRoom(db, login, room, """
            UPDATE messages SET delivery=$state
            WHERE login=$login AND room=$room AND id=$id AND outgoing=$outgoing AND delivery<>'delivered'
            """);
        query.Parameters.AddWithValue("$id", id.ToString());
        query.Parameters.AddWithValue("$outgoing", outgoing);
        query.Parameters.AddWithValue("$state", state);
        query.ExecuteNonQuery();
    }

    public Guid[] PendingReceipts(string login, Guid room)
    {
        using var db = Open();
        using var query = InRoom(db, login, room, """
            SELECT id FROM messages WHERE login=$login AND room=$room AND outgoing=0 AND delivery='pending'
            """);
        using var reader = query.ExecuteReader();
        var result = new List<Guid>();
        while (reader.Read()) result.Add(Guid.Parse(reader.GetString(0)));
        return result.ToArray();
    }

    public bool Received(string login, Guid room, Guid id)
    {
        using var db = Open();
        using var query = InRoom(db, login, room,
            "SELECT 1 FROM messages WHERE login=$login AND room=$room AND id=$id AND outgoing=0");
        query.Parameters.AddWithValue("$id", id.ToString());
        return query.ExecuteScalar() is not null;
    }

    public MessageInfo[] History(string login, Guid room)
    {
        using var db = Open();
        using var query = InRoom(db, login, room, """
            SELECT id, outgoing, created, kind, name, mime,
                   CASE WHEN kind='text' THEN CAST(body AS TEXT) ELSE caption END,
                   COALESCE(attachment_size, length(body)), delivery
            FROM messages WHERE login=$login AND room=$room ORDER BY created, rowid
            """);
        using var reader = query.ExecuteReader();
        var result = new List<MessageInfo>();
        while (reader.Read())
        {
            result.Add(new MessageInfo(Guid.Parse(reader.GetString(0)), reader.GetBoolean(1), reader.GetString(2),
                reader.GetString(3), reader.GetString(4), reader.GetString(5),
                reader.IsDBNull(6) ? null : reader.GetString(6), reader.GetInt64(7),
                reader.IsDBNull(8) ? null : reader.GetString(8)));
        }
        return result.ToArray();
    }

    public StoredAttachment? OpenAttachment(string login, Guid room, Guid id, bool outgoing)
    {
        using var db = Open();
        using var query = InRoom(db, login, room, """
            SELECT name, mime, attachment_size, CASE WHEN attachment_size IS NULL THEN body END FROM messages
            WHERE login=$login AND room=$room AND id=$id AND outgoing=$outgoing AND kind='file'
            """);
        query.Parameters.AddWithValue("$id", id.ToString());
        query.Parameters.AddWithValue("$outgoing", outgoing);
        using var reader = query.ExecuteReader();
        if (!reader.Read()) return null;
        if (reader.IsDBNull(2))
            return new StoredAttachment(reader.GetString(0), reader.GetString(1),
                new MemoryStream((byte[])reader[3], writable: false));

        string path = AttachmentPath(login, room, id, outgoing);
        try
        {
            return new StoredAttachment(reader.GetString(0), reader.GetString(1),
                new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, useAsync: true));
        }
        catch (FileNotFoundException) { return null; }
    }

    private string AttachmentPath(string login, Guid room, Guid id, bool outgoing)
    {
        string owner = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(login)));
        return Path.Combine(attachmentFolder, $"{owner}-{room:N}-{id:N}-{(outgoing ? 's' : 'r')}");
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    private static SqliteCommand InRoom(SqliteConnection db, string login, Guid room, string sql)
    {
        var query = db.CreateCommand();
        query.CommandText = sql;
        query.Parameters.AddWithValue("$login", login);
        query.Parameters.AddWithValue("$room", room.ToString());
        return query;
    }
}

internal sealed record MessageInfo(Guid Id, bool Outgoing, string Created, string Kind,
    string Name, string Mime, string? Text, long Size, string? Delivery);
internal sealed record StoredAttachment(string Name, string Mime, Stream Content);
