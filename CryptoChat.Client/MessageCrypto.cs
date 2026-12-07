using System.Security.Cryptography;
using System.Text;
using CryptoChat;
using CryptoLab1;

internal sealed class MessageCrypto(RoomInfo room, DiffieHellman exchange, string localLogin)
{
    private readonly byte[] secret = exchange.ComputeSharedSecret(localLogin == room.Alice
        ? room.BobPublicKey ?? throw new ClientError(409, "Собеседник ещё не передал открытое значение.")
        : room.AlicePublicKey);

    public async Task<EncryptedFragment> EncryptAsync(Guid id, int index, int count,
        byte[] plaintext, CancellationToken token, bool attachment = false)
    {
        token.ThrowIfCancellationRequested();
        byte[] iv = room.Settings.Mode == EncryptionMode.Ecb
            ? [] : RandomNumberGenerator.GetBytes(room.Settings.BlockSize);
        if (room.Settings.Mode == EncryptionMode.Ctr) iv[0] &= 0x7f;
        byte[] delta = room.Settings.Mode == EncryptionMode.RandomDelta
            ? RandomNumberGenerator.GetBytes(room.Settings.BlockSize) : [];
        if (delta.Length > 0) delta[^1] |= 1;

        var keys = Keys(localLogin, id, index);
        byte[] ciphertext = count == 0 ? [] : await Context(keys.Encryption, iv, delta, plaintext.Length).EncryptAsync(plaintext);
        token.ThrowIfCancellationRequested();
        var fragment = new EncryptedFragment(id, index, count, plaintext.Length, iv, delta, ciphertext, [], attachment);
        return fragment with { Tag = Authenticate(keys.Authentication, fragment) };
    }

    public void Verify(EncryptedFragment part)
    {
        var keys = Keys(room.Peer(localLogin), part.MessageId, part.Index);
        if (!CryptographicOperations.FixedTimeEquals(Authenticate(keys.Authentication, part), part.Tag))
            throw new ClientError(422, "Фрагмент не прошёл проверку целостности.");
    }

    public async Task<byte[]> DecryptAsync(EncryptedFragment part, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var keys = Keys(room.Peer(localLogin), part.MessageId, part.Index);
        byte[] plaintext = await Context(keys.Encryption, part.Iv, part.Delta, part.PlainLength)
            .DecryptAsync(part.Ciphertext);
        token.ThrowIfCancellationRequested();
        if (plaintext.Length != part.PlainLength)
            throw new ClientError(422, "Длина расшифрованного фрагмента отличается от ожидаемой.");
        return plaintext;
    }

    private (byte[] Encryption, byte[] Authentication) Keys(string sender, Guid message, int index)
    {
        string role = sender == room.Alice ? "alice" : "bob";
        byte[] info = Encoding.UTF8.GetBytes($"CryptoChat/v1/{room.Id:N}/{room.Settings.Algorithm}/" +
            $"{room.Settings.Mode}/{room.Settings.Padding}/{role}/{message:N}/{index}");
        byte[] keys = HKDF.DeriveKey(HashAlgorithmName.SHA256, secret, 48, room.Salt, info);
        return (keys[..16], keys[16..]);
    }

    private CipherContext Context(byte[] key, byte[] iv, byte[] delta, int plainLength)
    {
        IBlockCipher cipher = room.Settings.Algorithm == CipherAlgorithm.Rc5 ? new Rc5() : new Camellia();
        return new CipherContext(cipher, key, room.Settings.Mode, room.Settings.Padding, plainLength, iv, delta);
    }

    private static byte[] Authenticate(byte[] key, EncryptedFragment fragment)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: true);
        writer.Write(fragment.MessageId.ToByteArray());
        writer.Write(fragment.Index);
        writer.Write(fragment.Count);
        writer.Write(fragment.PlainLength);
        writer.Write(fragment.Iv.Length);
        writer.Write(fragment.Iv);
        writer.Write(fragment.Delta.Length);
        writer.Write(fragment.Delta);
        writer.Write(fragment.Ciphertext.Length);
        writer.Write(fragment.Ciphertext);
        if (fragment.Attachment) writer.Write(true);
        writer.Flush();
        return HMACSHA256.HashData(key, stream.GetBuffer().AsSpan(0, (int)stream.Length));
    }
}
