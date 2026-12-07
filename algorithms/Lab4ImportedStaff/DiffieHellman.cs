using System.Numerics;
using System.Security.Cryptography;

public sealed class DiffieHellman
{
    private const int ElementByteCount = 256;
    private static readonly BigInteger Modulus = new(
        Convert.FromHexString(
            "FFFFFFFFFFFFFFFFADF85458A2BB4A9AAFDC5620273D3CF1" +
            "D8B9C583CE2D3695A9E13641146433FBCC939DCE249B3EF9" +
            "7D2FE363630C75D8F681B202AEC4617AD3DF1ED5D5FD6561" +
            "2433F51F5F066ED0856365553DED1AF3B557135E7F57C935" +
            "984F0C70E0E68B77E2A689DAF3EFE8721DF158A136ADE735" +
            "30ACCA4F483A797ABC0AB182B324FB61D108A94BB2C8E3FB" +
            "B96ADAB760D7F4681D4F42A3DE394DF4AE56EDE76372BB19" +
            "0B07A7C8EE0A6D709E02FCE1CDF7E2ECC03404CD28342F61" +
            "9172FE9CE98583FF8E4F1232EEF28183C3FE3B1B4C6FAD73" +
            "3BB5FCBC2EC22005C58EF1837D1683B2C6F34A26C1B2EFFA" +
            "886B423861285C97FFFFFFFFFFFFFFFF"),
        isUnsigned: true,
        isBigEndian: true);

    private const int Generator = 2;
    private static readonly BigInteger SubgroupOrder = (Modulus - 1) / 2;
    private readonly BigInteger privateExponent;

    public byte[] PublicKey { get; }

    public DiffieHellman() : this(GeneratePrivateExponent()) { }

    public DiffieHellman(ReadOnlySpan<byte> exportedPrivateKey)
        : this(new BigInteger(exportedPrivateKey, isUnsigned: true, isBigEndian: true)) { }

    private DiffieHellman(BigInteger exponent)
    {
        if (exponent < 2 || exponent >= SubgroupOrder)
            throw new ArgumentOutOfRangeException(nameof(exponent));
        privateExponent = exponent;

        BigInteger publicValue = HelperFuncs.ModPow(Generator, privateExponent, Modulus);
        PublicKey = EncodeElement(publicValue);
    }

    public byte[] ExportPrivateKey() => EncodeElement(privateExponent);

    public byte[] ComputeSharedSecret(ReadOnlySpan<byte> peerPublicKey)
    {
        if (peerPublicKey.Length != ElementByteCount)
        {
            throw new FormatException($"Ошибка ComputeSharedSecret: открытый ключ должен занимать {ElementByteCount} байт.");
        }

        BigInteger peerValue = new(peerPublicKey, isUnsigned: true, isBigEndian: true);
        
        if (peerValue <= 1 || peerValue >= Modulus - 1 || HelperFuncs.ModPow(peerValue, SubgroupOrder, Modulus) != 1)
        {
            throw new FormatException("Ошибка ComputeSharedSecret: недопустимое значение открытого ключа Диффи–Хеллмана.");
        }

        BigInteger sharedSecret = HelperFuncs.ModPow(peerValue, privateExponent, Modulus);
        return EncodeElement(sharedSecret);
    }

    private static BigInteger GeneratePrivateExponent()
    {
        Span<byte> randomBytes = stackalloc byte[ElementByteCount];
        BigInteger exponent;

        do
        {
            RandomNumberGenerator.Fill(randomBytes);
            exponent = new BigInteger(randomBytes, isUnsigned: true, isBigEndian: true);
        }
        while (exponent < 2 || exponent >= SubgroupOrder);

        return exponent;
    }

    private static byte[] EncodeElement(BigInteger value)
    {
        byte[] valueBytes = value.ToByteArray(isUnsigned: true, isBigEndian: true);
        byte[] encoded = new byte[ElementByteCount];
        valueBytes.CopyTo(encoded, encoded.Length - valueBytes.Length);
        return encoded;
    }
}

