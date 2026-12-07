using System.Security.Cryptography;
using CryptoLab1;

var plaintext = Convert.FromHexString("0123456789ABCDEFFEDCBA9876543210");
var camellia = new Camellia();
foreach (var (suffix, expected) in new[]
{
    ("", "67673138549669730857065648EABE43"),
    ("0011223344556677", "B4993401B3E996F84EE5CEE7D79B09B9"),
    ("00112233445566778899AABBCCDDEEFF", "9ACC237DFF16D76C20EF7C919E3A7509")
})
{
    camellia.SetKey(Convert.FromHexString(Convert.ToHexString(plaintext) + suffix));
    Check(camellia.EncryptBlock(plaintext), Convert.FromHexString(expected));
    Check(camellia.DecryptBlock(Convert.FromHexString(expected)), plaintext);
}

var rc5 = new Rc5();
rc5.SetKey(Convert.FromHexString("915F4619BE41B2516355A50110A9CE91"));
Check(rc5.EncryptBlock(Convert.FromHexString("21A5DBEE154B8F6D")), Convert.FromHexString("F7C013AC5B2B8952"));
Check(rc5.DecryptBlock(Convert.FromHexString("F7C013AC5B2B8952")), Convert.FromHexString("21A5DBEE154B8F6D"));

var alice = new DiffieHellman();
var bob = new DiffieHellman();
Check(alice.ComputeSharedSecret(bob.PublicKey), bob.ComputeSharedSecret(alice.PublicKey));
Check(new DiffieHellman(alice.ExportPrivateKey()).PublicKey, alice.PublicKey);

int cases = 0;
foreach (IBlockCipher cipher in new IBlockCipher[] { rc5, camellia })
foreach (var mode in Enum.GetValues<EncryptionMode>())
foreach (var padding in Enum.GetValues<PaddingScheme>())
foreach (int size in new[] { 0, 1, cipher.BlockSizeBytes, cipher.BlockSizeBytes * 3 + 2, 4097 })
{
    byte[] data = RandomNumberGenerator.GetBytes(size);
    if (data.Length > 0) data[^1] = 0;
    byte[] key = RandomNumberGenerator.GetBytes(16);
    byte[] iv = RandomNumberGenerator.GetBytes(cipher.BlockSizeBytes);
    iv[0] &= 0x7f;
    byte[] delta = RandomNumberGenerator.GetBytes(cipher.BlockSizeBytes);
    delta[^1] |= 1;
    var context = new CipherContext(cipher, key, mode, padding, data.Length, iv, delta);
    Check(await context.DecryptAsync(await context.EncryptAsync(data)), data);
    cases++;
}

var zeros = new CipherContext(rc5, new byte[16], EncryptionMode.Ecb, PaddingScheme.Zeros, 3, null);
Check(await zeros.EncryptAsync([0x41, 0x00, 0x42]), rc5.EncryptBlock([0x41, 0, 0x42, 0, 0, 0, 0, 0]));

Console.WriteLine($"Camellia, RC5, DH, {cases} проверок режимов и набивок: OK");

static void Check(byte[] actual, byte[] expected)
{
    if (!actual.AsSpan().SequenceEqual(expected))
        throw new InvalidOperationException($"Получено {Convert.ToHexString(actual)}, ожидалось {Convert.ToHexString(expected)}");
}
