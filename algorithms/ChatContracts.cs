using CryptoLab1;

namespace CryptoChat;

public enum CipherAlgorithm { Camellia, Rc5 }

public sealed record ChatSettings(CipherAlgorithm Algorithm, EncryptionMode Mode, PaddingScheme Padding)
{
    public int BlockSize => Algorithm == CipherAlgorithm.Rc5 ? 8 : 16;
    public bool IsValid => Enum.IsDefined(Algorithm) && Enum.IsDefined(Mode) && Enum.IsDefined(Padding);
}

public sealed record Credentials(string Login, string Password);
public sealed record UserName(string Login);
public sealed record ContactInfo(string Login, string Status);
public sealed record ContactDecision(bool Accept);
public sealed record OpenRoom(string Peer, ChatSettings Settings, byte[] PublicKey, byte[] Salt);
public sealed record JoinRoom(byte[]? PublicKey);
public sealed record RoomInfo(Guid Id, string Alice, string Bob, ChatSettings Settings,
    byte[] AlicePublicKey, byte[]? BobPublicKey, byte[] Salt,
    bool AliceOnline, bool BobOnline, bool Closed)
{
    public bool Contains(string login) => login == Alice || login == Bob;
    public bool IsOnline(string login) => login == Alice ? AliceOnline : BobOnline;
    public string Peer(string login) => login == Alice ? Bob : Alice;
    public bool Ready => !Closed && AliceOnline && BobOnline && BobPublicKey is not null;
}

public sealed record EncryptedFragment(Guid MessageId, int Index, int Count, int PlainLength,
    byte[] Iv, byte[] Delta, byte[] Ciphertext, byte[] Tag, bool Attachment = false)
{
    public const int PartSize = 32 * 1024;
    public const int MaxParts = int.MaxValue / PartSize;
    public const long MaxAttachmentBytes = 8L * 1024 * 1024 * 1024;
    public const int AttachmentPartSize = 512 * 1024;
    public const int AttachmentHeaderSize = 1024 * 1024;

    public static long AttachmentPartCount(long length) =>
        length / AttachmentPartSize + (length % AttachmentPartSize == 0 ? 1 : 2);
}

public sealed record FragmentDelivery(Guid Receipt, EncryptedFragment Fragment);

public sealed record ChatContent(string Kind, string Name, string Mime, byte[] Data, string? Caption = null);
public sealed record AttachmentHeader(string Name, string Mime, string? Caption, long Length);

public sealed record DeliveryUpdate(Guid MessageId, string Status);
public sealed record DeliveryReceipt(string Status);

public static class DeliveryStates
{
    public const string Pending = "pending";
    public const string Delivered = "delivered";
    public const string Undelivered = "undelivered";
    public const string Error = "error";

    public static bool IsFinal(string status) => status is Delivered or Undelivered or Error;
}
